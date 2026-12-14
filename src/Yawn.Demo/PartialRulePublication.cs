using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record PartialRuleProposal(
    string Id, int Version, string PolicyReference, string PolicyDigest, string ProposedBy,
    ImmutableArray<string> Requires, string Conclusion);

internal static class PartialRuleJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static string Write(PartialRuleProposal proposal) => JsonSerializer.Serialize(proposal, Options);

    public static string Digest(PartialRuleProposal proposal) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Write(proposal))));

    public static PartialRuleProposal Read(string json)
    {
        try
        {
            var proposal = JsonSerializer.Deserialize<PartialRuleProposal>(json, Options);
            if (proposal is null || proposal.Version < 1 || string.IsNullOrWhiteSpace(proposal.Id) ||
                string.IsNullOrWhiteSpace(proposal.PolicyReference) || string.IsNullOrWhiteSpace(proposal.PolicyDigest) ||
                string.IsNullOrWhiteSpace(proposal.ProposedBy) || string.IsNullOrWhiteSpace(proposal.Conclusion) ||
                proposal.Requires.IsDefault || proposal.Requires.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("A complete scoped rule proposal is required.");
            return proposal;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The rule proposal is not valid JSON for the partial-payment contract.");
        }
    }
}

internal enum PublicationStatus { Proposed, Validated, Published, Rejected, Retired }
internal enum RuleReviewKind { Human, ScriptedDemo }
internal sealed record RuleApproval(string Reviewer, RuleReviewKind Kind, string ProposalDigest, DateTimeOffset At);
internal sealed record PublicationEvent(PublicationStatus Status, DateTimeOffset At, string Detail);
internal sealed record ValidationCheck(string CaseId, Truth ExpectedPremise, Truth? ActualPremise)
{
    public bool Passed => ExpectedPremise == ActualPremise;
}

// The active definition can only be obtained from this publication state.
internal sealed class PartialRulePublication
{
    private readonly TimeProvider clock;
    private RuleDefinition? definition;
    private DateTimeOffset? validatedAt;

    public PartialRulePublication(string json, PartialPaymentPolicy policy, TimeProvider clock)
    {
        Proposal = PartialRuleJson.Read(json);
        CurrentPolicy = policy;
        this.clock = clock;
        Transition(PublicationStatus.Proposed, $"Proposal by {Proposal.ProposedBy} cites {Proposal.PolicyReference}.");
    }

    public PartialRuleProposal Proposal { get; }
    public PartialPaymentPolicy CurrentPolicy { get; private set; }
    public PublicationStatus Status { get; private set; }
    public ImmutableArray<PublicationEvent> History { get; private set; } = [];
    public ImmutableArray<ValidationCheck> Checks { get; private set; } = [];
    public RuleApproval? Approval { get; private set; }

    public void Validate()
    {
        Require(PublicationStatus.Proposed);
        if (Proposal.PolicyReference != CurrentPolicy.Reference || Proposal.PolicyDigest != CurrentPolicy.Digest ||
            !CurrentPolicy.PermitsPartialPayment)
        {
            Transition(PublicationStatus.Rejected, "The proposal does not match an active permitting policy.");
            return;
        }

        RuleDefinition candidate;
        try
        {
            candidate = PartialPaymentDomain.Compile(Proposal);
        }
        catch (ArgumentException error)
        {
            Transition(PublicationStatus.Rejected, error.Message);
            return;
        }

        var asOf = clock.GetUtcNow();
        var cases = CurrentPolicy.RequiresCorroboration ? ValidationCases.Concat(CorroborationCases) : ValidationCases;
        Checks = [.. cases.Select(pair =>
        {
            var (invoice, expected) = pair;
            if (expected == Truth.Satisfied && !CurrentPolicy.RequiresCorroboration)
                invoice = invoice with { WarehouseCorroboration = Truth.Unknown };
            var result = PartialPaymentDomain.Plan(PartialPaymentDomain.Inspect(invoice, CurrentPolicy, asOf), candidate);
            return new ValidationCheck(invoice.Id, expected, result.Premise);
        })];
        if (Checks.Any(check => !check.Passed))
        {
            Transition(PublicationStatus.Rejected, "A validation fixture disagreed with the proposed rule.");
            return;
        }

        definition = candidate;
        validatedAt = asOf;
        Transition(PublicationStatus.Validated, $"Matched {Checks.Length} independent validation expectations.");
    }

    public void Publish(RuleApproval approval)
    {
        Require(PublicationStatus.Validated);
        if (string.IsNullOrWhiteSpace(approval.Reviewer) || approval.Reviewer == Proposal.ProposedBy ||
            !Enum.IsDefined(approval.Kind) || approval.ProposalDigest != PartialRuleJson.Digest(Proposal) ||
            approval.At < validatedAt || approval.At > clock.GetUtcNow())
            throw new ArgumentException("Publication requires a distinct reviewer and approval of the validated proposal digest.");

        Approval = approval;
        Transition(PublicationStatus.Published, $"Approved by {approval.Reviewer} ({approval.Kind}).");
    }

    public void ReplacePolicy(PartialPaymentPolicy replacement)
    {
        if (replacement.Id != CurrentPolicy.Id || replacement.Version <= CurrentPolicy.Version)
            throw new ArgumentException("A policy replacement must advance the same policy's version.", nameof(replacement));
        var previous = CurrentPolicy;
        CurrentPolicy = replacement;
        definition = null;
        if (Status is PublicationStatus.Validated or PublicationStatus.Published)
            Transition(PublicationStatus.Retired, $"Policy changed from {previous.Reference} to {replacement.Reference}.");
    }

    public EligibilityResult Evaluate(PartialSnapshot snapshot)
    {
        if (snapshot.Policy != CurrentPolicy)
            throw new InvalidOperationException("Reacquire evidence under the current policy version.");
        return PartialPaymentDomain.Plan(snapshot, Status == PublicationStatus.Published ? definition : null);
    }

    private void Require(PublicationStatus expected)
    {
        if (Status != expected)
            throw new InvalidOperationException($"Expected rule status {expected}, found {Status}.");
    }

    private void Transition(PublicationStatus next, string detail)
    {
        Status = next;
        History = History.Add(new(next, clock.GetUtcNow(), detail));
    }

    private static readonly (PartialInvoice Invoice, Truth Premise)[] ValidationCases =
    [
        (new("validate-partial", "V-validation-A", 7, 3, 1_200), Truth.Satisfied),
        (new("validate-no-scope", "V-validation-A", 7, 3, 1_200, PolicyApplies: false), Truth.Unsatisfied),
        (new("validate-full", "V-validation-A", 7, 7, 1_200), Truth.Unsatisfied),
        (new("validate-empty", "V-validation-A", 7, 0, 1_200), Truth.Unsatisfied),
        (new("validate-no-link", "V-validation-A", 7, 3, 1_200, VendorLinked: false), Truth.Unsatisfied),
        (new("validate-suspended", "V-validation-A", 7, 3, 1_200, Authorization: Truth.Unsatisfied), Truth.Unsatisfied),
        (new("validate-receipt-unknown", "V-validation-A", 7, 3, 1_200, ReceiptConfirmed: Truth.Unknown), Truth.Unknown),
        (new("validate-stale", "V-validation-A", 7, 3, 1_200, ExpiredReceipt: true), Truth.Unknown),
        (new("validate-conflicting", "V-validation-A", 7, 3, 1_200, ConflictingReceipt: true), Truth.Unknown)
    ];

    private static readonly (PartialInvoice Invoice, Truth Premise)[] CorroborationCases =
    [
        (new("validate-warehouse-disagrees", "V-validation-A", 7, 3, 1_200,
            WarehouseCorroboration: Truth.Unsatisfied), Truth.Unsatisfied),
        (new("validate-warehouse-unknown", "V-validation-A", 7, 3, 1_200,
            WarehouseCorroboration: Truth.Unknown), Truth.Unknown)
    ];
}
