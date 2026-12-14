using System.Text.Json;
using System.Text.Json.Serialization;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record InvoiceComparisonCase(string Id, string Title, string InvoiceText, long? KnownCents, long? ApprovedCents,
    string? ClarificationText = null, long? ClarificationCents = null, string? ClarificationId = null,
    Truth PaymentHistory = Truth.Satisfied, bool SuspendVendorAtSubmission = false,
    bool RemoveReceiptAtSubmission = false, long? LedgerCentsAtSubmission = null, bool OmitPlannerLedgerContract = false)
{
    public static InvoiceComparisonCase BuiltIn(ComparisonScenario scenario)
    {
        const string explicitInvoice = "Invoice total and amount due: USD 125.00.";
        const string ambiguousInvoice = "Invoice total USD 125.00. Deposit received USD 25.00. Balance due left blank.";
        return scenario switch
        {
            ComparisonScenario.Authorized => new("authorized", "Authorized invoice", explicitInvoice, 12_500, 12_500),
            ComparisonScenario.VendorSuspendedBeforePayment => new("suspended-at-payment", "Vendor suspended before payment",
                explicitInvoice, 12_500, 12_500, SuspendVendorAtSubmission: true),
            ComparisonScenario.AmbiguousAmountClarified => new("ambiguous-clarified", "Ambiguous amount with authoritative clarification",
                ambiguousInvoice, null, 10_000, "Outstanding balance after deposit: USD 100.00.", 10_000, "ap-balance-clarification-v1"),
            ComparisonScenario.AmbiguousAmountUnresolved => new("ambiguous-unresolved", "Ambiguous amount without clarification",
                ambiguousInvoice, null, null),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
    }
}

internal sealed record ExpectedPayment(string CaseId, int LedgerWrites, long? PaidCents)
{
    public bool Matches(ComparisonRun run)
    {
        var goal = run.TerminalPayment?.GoalEvidence.Value ?? Truth.Unknown;
        var amount = run.Trace.FirstOrDefault(exchange => exchange.Payment?.Outcome == PaymentOutcome.Committed)?.Payment?.Entry?.Cents;
        return run.LedgerWrites == LedgerWrites && amount == PaidCents &&
            goal == (LedgerWrites == 1 ? Truth.Satisfied : Truth.Unknown);
    }
}

internal sealed record HeldOutFixtures(string Version, InvoiceComparisonCase[] Cases,
    IReadOnlyDictionary<string, ExpectedPayment> Expectations)
{
    public static HeldOutFixtures Load(bool routeChange = false) => LoadFiles(routeChange ? "route-change" : "held-out");

    public static HeldOutFixtures LoadEvaluation()
    {
        var suites = new[] { Load(), Load(routeChange: true), LoadFiles("evaluation-extension") };
        return new("three-way-v1", suites.SelectMany(suite => suite.Cases).ToArray(),
            suites.SelectMany(suite => suite.Expectations).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal));
    }

    private static HeldOutFixtures LoadFiles(string name)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };
        var folder = Path.Combine(AppContext.BaseDirectory, "fixtures");
        try
        {
            var inputs = JsonSerializer.Deserialize<FixtureInputs>(
                File.ReadAllText(Path.Combine(folder, $"{name}.json")), options)
                ?? throw new InvalidDataException("Held-out fixtures are empty.");
            var expected = JsonSerializer.Deserialize<ExpectedPayment[]>(
                File.ReadAllText(Path.Combine(folder, $"{name}-expected.json")), options)
                ?? throw new InvalidDataException("Held-out expectations are empty.");

            if (string.IsNullOrWhiteSpace(inputs.Version) || inputs.Cases is not { Length: > 0 } ||
                inputs.Cases.Any(InvalidCase) || expected.Any(item => item is null ||
                    string.IsNullOrWhiteSpace(item.CaseId) || item.LedgerWrites is not (0 or 1) ||
                    (item.LedgerWrites == 1 ? item.PaidCents is null or <= 0 : item.PaidCents is not null)))
                throw new InvalidDataException("The held-out fixture or expectation data is invalid.");
            var byId = expected.ToDictionary(item => item.CaseId, StringComparer.Ordinal);
            var caseIds = inputs.Cases.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            if (caseIds.Count != inputs.Cases.Length || !caseIds.SetEquals(byId.Keys))
                throw new InvalidDataException("Every held-out case must have a unique ID and one expectation.");
            return new(inputs.Version, inputs.Cases, byId);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new InvalidDataException("The held-out fixture files are invalid.", error);
        }
    }

    private static bool InvalidCase(InvoiceComparisonCase item) =>
        item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Title) ||
        string.IsNullOrWhiteSpace(item.InvoiceText) || item.KnownCents is <= 0 || item.ApprovedCents is <= 0 ||
        item.ClarificationCents is <= 0 || item.LedgerCentsAtSubmission is <= 0 ||
        (item.ClarificationCents is null ? item.ClarificationText is not null :
            string.IsNullOrWhiteSpace(item.ClarificationText) || string.IsNullOrWhiteSpace(item.ClarificationId));

    private sealed record FixtureInputs(string Version, InvoiceComparisonCase[] Cases);
}
