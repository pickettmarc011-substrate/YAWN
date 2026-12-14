using System.Collections.Concurrent;
using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class PaymentApprovalTests
{
    private const long Cents = 12_500;
    private const string Key = "payment";
    private const string Reviewer = "fixture-reviewer";

    [Fact]
    public void PendingPaymentReusesTheExactRequestAndApprovalResumesOnce()
    {
        var (fixture, clock) = SetUp();
        var plan = fixture.FindReceiptPaymentPlan(Cents);
        var pending = fixture.Execute(plan, Key);
        var repeated = fixture.Execute(plan, Key);
        var request = Assert.IsType<ApprovalRequest>(pending.Approval);
        Assert.Equal(PaymentOutcome.AwaitingApproval, pending.Outcome);
        Assert.Equal(PaymentOutcome.AwaitingApproval, repeated.Outcome);
        Assert.Equal(request, repeated.Approval);
        Assert.Equal(ApprovalStatus.Pending, request.Status);
        Assert.Equal(new Condition("PaymentApproved",
            [InvoiceFixture.InvoiceId, InvoiceFixture.VendorId, Term.Constant(InvoiceFixture.AmountType, "12500")]),
            request.Scope);
        Assert.Equal(0, pending.LedgerCount);
        Assert.Equal(0, repeated.LedgerCount);
        Assert.Null(pending.InvalidatedNodeId);

        clock.Now = clock.Now.AddMinutes(1);
        var decision = fixture.DecideApproval(request.Id, ApprovalStatus.Approved, Reviewer);
        Assert.Equal(clock.Now, decision.DecidedAt);
        Assert.Equal(Reviewer, decision.Reviewer);
        Assert.Equal(decision, fixture.DecideApproval(request.Id, ApprovalStatus.Approved, Reviewer));
        var resumed = fixture.Execute(plan, Key);
        var replay = fixture.Execute(plan, Key);
        Assert.Equal(PaymentOutcome.Committed, resumed.Outcome);
        Assert.Equal(repeated.Payment, resumed.Payment);
        Assert.Equal(Truth.Satisfied, resumed.GoalEvidence.Value);
        Assert.Equal(1, resumed.LedgerCount);
        Assert.Equal(PaymentOutcome.Replayed, replay.Outcome);
        Assert.Equal(1, replay.LedgerCount);
        var check = Assert.Single(resumed.Checks.Where(item => item.Condition.Equals(request.Scope)));
        Assert.Equal($"{request.Id}-decision", Assert.Single(check.EvidenceIds));
    }

    [Fact]
    public void DenialIsRecordedAndCannotBeOverwrittenByRerunningPayment()
    {
        var (fixture, _) = SetUp();
        var plan = fixture.FindReceiptPaymentPlan(Cents);
        var request = Assert.IsType<ApprovalRequest>(fixture.Execute(plan, Key).Approval);
        var decision = fixture.DecideApproval(request.Id, ApprovalStatus.Denied, Reviewer);
        var stopped = fixture.Execute(plan, Key);
        var repeated = fixture.Execute(plan, "new-payment-key");

        Assert.Equal(PaymentOutcome.Denied, stopped.Outcome);
        Assert.Equal(PaymentOutcome.Denied, repeated.Outcome);
        Assert.Equal(decision, stopped.Approval);
        Assert.Equal(decision, repeated.Approval);
        Assert.Equal(plan.RootId, stopped.InvalidatedNodeId);
        Assert.Equal(0, repeated.LedgerCount);
        Assert.Equal(Truth.Unsatisfied, Assert.Single(stopped.Checks.Where(check => check.Condition.Equals(request.Scope))).Value);
        Assert.Throws<InvalidOperationException>(() =>
            fixture.DecideApproval(request.Id, ApprovalStatus.Approved, Reviewer));
    }

    [Fact]
    public void FreshApprovalCannotBypassAuthorizationThatExpiredDuringThePause()
    {
        var (fixture, clock) = SetUp();
        var plan = fixture.FindReceiptPaymentPlan(Cents);
        var request = Assert.IsType<ApprovalRequest>(fixture.Execute(plan, Key).Approval);
        var beforePause = fixture.Facts;
        clock.Now = beforePause.Authorization.ExpiresAt!.Value;
        fixture.Facts = PaymentFacts.At(clock.Now, Cents) with
        {
            Approval = null,
            Authorization = beforePause.Authorization
        };
        fixture.DecideApproval(request.Id, ApprovalStatus.Approved, Reviewer);

        var stopped = fixture.Execute(plan, Key);
        Assert.Equal(PaymentOutcome.Blocked, stopped.Outcome);
        Assert.Equal(0, stopped.LedgerCount);
        Assert.Equal(Truth.Satisfied, Assert.Single(stopped.Checks.Where(check => check.Condition.Equals(request.Scope))).Value);
        Assert.Equal("NotCurrent", Assert.Single(stopped.Checks.Where(check => check.Condition.Predicate == "Authorized")).Basis);
    }

    [Fact]
    public void AnApprovedAmountDoesNotAuthorizeAChangedAmount()
    {
        var (fixture, clock) = SetUp();
        var initialPlan = fixture.FindReceiptPaymentPlan(Cents);
        var first = Assert.IsType<ApprovalRequest>(fixture.Execute(initialPlan, Key).Approval);
        fixture.DecideApproval(first.Id, ApprovalStatus.Approved, Reviewer);
        clock.Now = clock.Now.AddMinutes(1);
        fixture.Facts = PaymentFacts.At(clock.Now, Cents + 1) with { Approval = null };

        var replacement = fixture.Execute(fixture.FindReceiptPaymentPlan(Cents + 1), Key);
        var second = Assert.IsType<ApprovalRequest>(replacement.Approval);
        Assert.Equal(PaymentOutcome.AwaitingApproval, replacement.Outcome);
        Assert.NotEqual(first.Id, second.Id);
        Assert.NotEqual(first.Scope, second.Scope);
        Assert.Equal(0, replacement.LedgerCount);
    }

    [Fact]
    public void ConcurrentPendingAttemptsReuseOneApprovalRequest()
    {
        var (fixture, _) = SetUp();
        var plan = fixture.FindReceiptPaymentPlan(Cents);
        var outcomes = new ConcurrentBag<PaymentResult>();
        Parallel.Invoke(
            () => outcomes.Add(fixture.Execute(plan, "first")),
            () => outcomes.Add(fixture.Execute(plan, "second")));
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, result =>
        {
            Assert.Equal(PaymentOutcome.AwaitingApproval, result.Outcome);
            Assert.Equal(0, result.LedgerCount);
        });
        Assert.Single(outcomes.Select(result => result.Approval).Distinct());
    }

    private static (PaymentFixture Fixture, FixtureClock Clock) SetUp()
    {
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        return (new PaymentFixture(clock, PaymentFacts.At(clock.Now, Cents) with { Approval = null }), clock);
    }
}
