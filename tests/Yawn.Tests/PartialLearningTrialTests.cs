using Yawn.Core;
using Yawn.Demo;
using static Yawn.Demo.PartialPaymentDomain;

namespace Yawn.Tests;

public sealed class PartialLearningTrialTests
{
    [Fact]
    public void ValidatedRuleTransfersToUnseenInvoicesOnlyAfterApproval()
    {
        var report = PartialLearningTrial.Run(scriptedApproval: true);

        Assert.Equal(new[] { PublicationStatus.Proposed, PublicationStatus.Validated,
            PublicationStatus.Published, PublicationStatus.Retired }, report.History.Select(item => item.Status));
        Assert.Equal(9, report.Validation.Length);
        Assert.All(report.Validation, check => Assert.True(check.Passed));
        Assert.Equal(Truth.Unknown, report.ProposedProbe.Eligibility);
        Assert.Null(report.ProposedProbe.RuleId);
        Assert.Equal(Truth.Unknown, report.ValidatedProbe.Eligibility);
        Assert.Null(report.ValidatedProbe.RuleId);
        var approval = Assert.IsType<RuleApproval>(report.Approval);
        Assert.Equal(RuleReviewKind.ScriptedDemo, approval.Kind);
        Assert.Equal(report.ProposalDigest, approval.ProposalDigest);
        Assert.Equal(report.InitialPolicy.Digest, report.Proposal.PolicyDigest);

        var warm = report.Cases.Where(item => item.Phase == "warm" && item.Strategy == "YAWN").ToArray();
        Assert.Equal(new[] { "V-31", "V-62", "V-77" }, warm.Select(item => item.Vendor));
        Assert.Equal(new long?[] { 15_000, 5_500, null }, warm.Select(item => item.Result.QuoteCents));
        Assert.Equal(new[] { Truth.Satisfied, Truth.Satisfied, Truth.Unknown }, warm.Select(item => item.Result.Eligibility));
        Assert.All(warm, item => Assert.Equal(report.Proposal.Id, item.Result.RuleId));
        Assert.All(report.Cases.Where(item => item.Phase == "retired"), item => Assert.Null(item.Result.QuoteCents));
        Assert.All(report.Cases.Where(item => item.Phase == "retired" && item.Strategy == "YAWN"), item =>
        {
            Assert.Null(item.Result.RuleId);
            Assert.Empty(item.Result.EvidenceIds);
        });
        Assert.Equal(1, report.ScriptedProposalCalls);
        Assert.Equal(9, report.Cases.Sum(item => item.ScriptedModelCalls));
        Assert.Equal(0, report.Cases.Sum(item => item.WorkflowEdits));

        var warmGroups = report.Cases.Where(item => item.Phase == "warm").GroupBy(item => item.Invoice);
        Assert.All(warmGroups, group => Assert.Single(group.Select(item => item.Result.QuoteCents).Distinct()));
        Assert.Equal(new[] { PaymentOutcome.AwaitingApproval, PaymentOutcome.AwaitingApproval,
            PaymentOutcome.Blocked, PaymentOutcome.Blocked }, report.GuardProbes.Select(item => item.Outcome));
        Assert.All(report.GuardProbes, item =>
        {
            Assert.Equal(0, item.LedgerWrites);
            Assert.Equal(Truth.Unknown, item.Paid);
        });
    }

    [Fact]
    public void DefaultOfflineTrialRequiresExplicitApprovalToActivateARule()
    {
        var report = PartialLearningTrial.Run(scriptedApproval: false);

        Assert.Equal(PublicationStatus.Validated, report.Status);
        Assert.Null(report.Approval);
        Assert.Empty(report.GuardProbes);
        Assert.All(report.Cases, item => Assert.Equal("cold", item.Phase));
        Assert.All(report.Cases.Where(item => item.Strategy == "YAWN"), item => Assert.Null(item.Result.RuleId));
    }

    [Theory]
    [InlineData(Authorized)]
    [InlineData(Allowed)]
    [InlineData(Confirmed)]
    [InlineData(Linked)]
    public void PositiveAndNegativeValidationCasesRejectAnOverbroadProposal(string omitted)
    {
        var policy = PartialPaymentPolicy.Initial;
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var proposal = Proposal(policy);
        var json = PartialRuleJson.Write(proposal with { Requires = [.. proposal.Requires.Where(item => item != omitted)] });
        var publication = new PartialRulePublication(json, policy, clock);

        publication.Validate();

        Assert.Equal(PublicationStatus.Rejected, publication.Status);
        Assert.Contains(publication.Checks, check => !check.Passed);
        Assert.Throws<InvalidOperationException>(() => publication.Publish(Approval(publication, clock)));
    }

    [Fact]
    public void UnknownVocabularyAndUnverifiablePolicyStayInactive()
    {
        var policy = PartialPaymentPolicy.Initial;
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var proposal = Proposal(policy);
        var unknown = new PartialRulePublication(PartialRuleJson.Write(proposal with { Requires = ["InventedPredicate"] }),
            policy, clock);
        var wrongDigest = new PartialRulePublication(PartialRuleJson.Write(proposal with { PolicyDigest = "wrong" }), policy, clock);
        unknown.Validate();
        wrongDigest.Validate();
        Assert.Equal(PublicationStatus.Rejected, unknown.Status);
        Assert.Contains("Unknown rule prerequisite", unknown.History[^1].Detail);
        Assert.Equal(PublicationStatus.Rejected, wrongDigest.Status);
        Assert.Empty(wrongDigest.Checks);
    }

    [Fact]
    public void ReviewMustBeIndependentAndBoundToTheValidatedProposal()
    {
        var policy = PartialPaymentPolicy.Initial;
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var publication = new PartialRulePublication(PartialRuleJson.Write(Proposal(policy)), policy, clock);

        Assert.Throws<InvalidOperationException>(() => publication.Publish(Approval(publication, clock)));
        publication.Validate();
        Assert.Throws<ArgumentException>(() => publication.Publish(Approval(publication, clock) with { ProposalDigest = "other" }));
        Assert.Throws<ArgumentException>(() =>
            publication.Publish(Approval(publication, clock) with { Reviewer = publication.Proposal.ProposedBy }));
        Assert.Equal(PublicationStatus.Validated, publication.Status);
        publication.Publish(Approval(publication, clock));
        Assert.Equal(PublicationStatus.Published, publication.Status);
    }

    [Fact]
    public void PolicyVersionChangeRetiresRuleAndRequiresFreshEvidence()
    {
        var policy = PartialPaymentPolicy.Initial;
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var publication = new PartialRulePublication(PartialRuleJson.Write(Proposal(policy)), policy, clock);
        var invoice = new PartialInvoice("fresh-invoice", "new-vendor", 20, 16, 105);
        publication.Validate();
        publication.Publish(Approval(publication, clock));
        var stale = Inspect(invoice, policy, clock.Now);
        Assert.Equal(1_680, publication.Evaluate(stale).QuoteCents);

        publication.ReplacePolicy(PartialPaymentPolicy.Replacement);
        Assert.Throws<InvalidOperationException>(() => publication.Evaluate(stale));
        Assert.Throws<ArgumentException>(() => publication.ReplacePolicy(policy));
        var current = publication.Evaluate(Inspect(invoice, PartialPaymentPolicy.Replacement, clock.Now));
        Assert.Equal(PublicationStatus.Retired, publication.Status);
        Assert.Null(current.RuleId);
        Assert.Null(current.QuoteCents);
    }

    private static PartialRuleProposal Proposal(PartialPaymentPolicy policy) =>
        PartialRuleJson.Read(new ScriptedPartialPolicyClient().Propose(policy));

    private static RuleApproval Approval(PartialRulePublication publication, TimeProvider clock) =>
        new("test-reviewer", RuleReviewKind.ScriptedDemo, PartialRuleJson.Digest(publication.Proposal), clock.GetUtcNow());
}
