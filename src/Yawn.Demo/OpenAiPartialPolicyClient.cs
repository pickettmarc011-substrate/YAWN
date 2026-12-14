using System.Collections.Immutable;
using System.Text.Json;
using static Yawn.Demo.PartialPaymentDomain;

namespace Yawn.Demo;

internal sealed class OpenAiPartialPolicyClient(HttpClient http, string model, int maxTokens, int maxCalls, string? apiKey = null)
{
    private readonly OpenAiResponseSession session = new(http, model, new(maxCalls, maxTokens, 512), apiKey);

    private static readonly IReadOnlyDictionary<string, string> Vocabulary = new Dictionary<string, string>
    {
        [Linked] = "The invoice belongs to the stated vendor.",
        [Authorized] = "The vendor is currently authorized.",
        [Confirmed] = "The positive received quantity is confirmed and below the order quantity.",
        [Allowed] = "The active policy permits partial payment and applies to this invoice.",
        [Corroborated] = "An independent warehouse count corroborates the received quantity."
    };

    public string Model => model;
    public ImmutableArray<ModelGeneration> Generations => session.Generations;

    public async Task<string> ProposeAsync(PartialPaymentPolicy policy, CancellationToken cancellationToken)
    {
        const string instructions = """
            Translate the authoritative synthetic policy into a conjunction for partial-payment eligibility.
            Return the names of all required predicates from the vocabulary. Include policy scope.
            Return an empty array if the policy cannot be represented with these predicates.
            """;
        var schema = new { type = "array", items = new { type = "string", @enum = Vocabulary.Keys.ToArray() } };
        var input = new { policy = policy.Text, vocabulary = Vocabulary };
        var result = await GenerateAsync(instructions, input, "requires", schema, ModelPurpose.RuleProposal, cancellationToken);
        if (result.ValueKind != JsonValueKind.Array || result.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new InvalidDataException("Expected predicate names in the policy proposal.");
        var requirements = result.EnumerateArray().Select(item => item.GetString()!).ToImmutableArray();
        return PartialRuleJson.Write(new("confirmed-partial-receipt", policy.Version, policy.Reference, policy.Digest,
            $"openai/{session.Generations[^1].ResponseModel ?? model}", requirements, Eligible));
    }

    public async Task<long?> DecideAsync(PartialSnapshot snapshot, CancellationToken cancellationToken)
    {
        const string instructions = """
            Use the synthetic policy and supplied evidence to decide partial-payment eligibility for one invoice.
            Return received units times unit price in integer USD cents only if all policy requirements are established.
            Return null if a policy requirement is unsatisfied, unknown, stale, or conflicting.
            """;
        var input = new
        {
            policy = snapshot.Policy.Text,
            vocabulary = Vocabulary,
            snapshot.AsOf,
            snapshot.Invoice.ReceivedUnits,
            snapshot.Invoice.UnitCents,
            observations = snapshot.Observations.Select(item => new
            {
                condition = item.GroundCondition.Predicate,
                value = item.Value.ToString(),
                item.ObservedAt,
                item.ExpiresAt
            })
        };
        var schema = new { type = new[] { "integer", "null" } };
        var result = await GenerateAsync(instructions, input, "cents", schema, ModelPurpose.PolicyDecision, cancellationToken);
        if (result.ValueKind == JsonValueKind.Null)
            return null;
        if (result.ValueKind != JsonValueKind.Number || !result.TryGetInt64(out var cents) || cents <= 0)
            throw new InvalidDataException("Expected a positive quote in cents or null.");
        return cents;
    }

    private async Task<JsonElement> GenerateAsync(string instructions, object input, string key, object propertySchema,
        ModelPurpose purpose, CancellationToken cancellationToken)
    {
        var output = await session.GenerateAsync(new()
        {
            ["instructions"] = instructions,
            ["input"] = JsonSerializer.Serialize(input),
            ["text"] = new
            {
                format = new
                {
                    type = "json_schema", name = $"partial_policy_{key}", strict = true,
                    schema = new
                    {
                        type = "object", properties = new Dictionary<string, object> { [key] = propertySchema },
                        required = new[] { key }, additionalProperties = false
                    }
                }
            }
        }, purpose, preserveReasoning: false, cancellationToken);
        using var document = JsonDocument.Parse(InvoiceToolWire.ReadStructuredText(output));
        if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().Count() != 1 ||
            !document.RootElement.TryGetProperty(key, out var value))
            throw new InvalidDataException("OpenAI returned an unexpected structured policy response.");
        return value.Clone();
    }
}
