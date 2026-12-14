using System.Collections.Concurrent;
using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class PaymentFixtureTests
{
    private const long Cents = 12_500;

    [Fact]
    public void SuspensionAfterPlanningInvalidatesPaymentAndLeavesLedgerEmpty()
    {
        var (fixture, clock) = SetUp();
        var candidate = fixture.FindReceiptPaymentPlan(Cents);
        var previouslyAuthorized = Assert.Single(candidate.Nodes.Where(node => node.Condition.Predicate == "Authorized"));
        Assert.Equal(Truth.Satisfied, previouslyAuthorized.CurrentEvidence.Value);
        Assert.True(candidate.StructurallyResolved);
        clock.Now = clock.Now.AddMinutes(1);
        var facts = fixture.Facts;
        fixture.Facts = facts with
        {
            Authorization = facts.Authorization with
            {
                Id = "vendor-suspended",
                Value = Truth.Unsatisfied,
                ObservedAt = clock.Now
            }
        };

        var result = fixture.Execute(candidate, "request");

        Assert.Equal(PaymentOutcome.Blocked, result.Outcome);
        Assert.Equal(candidate.RootId, result.InvalidatedNodeId);
        Assert.Equal(0, result.LedgerCount);
        Assert.Null(result.Entry);
        Assert.Equal(Truth.Unknown, result.GoalEvidence.Value);
        Assert.Equal(Truth.Unknown, fixture.Plan(Cents).GoalEvidence.Value);
        var current = Assert.Single(result.Checks.Where(check => check.Condition.Predicate == "Authorized"));
        Assert.Equal(Truth.Unsatisfied, current.Value);
        Assert.Equal("vendor-suspended", Assert.Single(current.EvidenceIds));
    }

    [Fact]
    public void CommitVerifiesPaidAndRetryOrDifferentKeyLeavesOneLedgerEntry()
    {
        var (fixture, _) = SetUp();
        var candidate = fixture.FindReceiptPaymentPlan(Cents);
        var otherAmount = fixture.FindReceiptPaymentPlan(Cents - 1);
        var committed = fixture.Execute(candidate, "request");
        var retry = fixture.Execute(candidate, "request");
        var duplicate = fixture.Execute(candidate, "new-request");
        var changedPayload = fixture.Execute(otherAmount, "request");

        Assert.Equal(PaymentOutcome.Committed, committed.Outcome);
        Assert.Equal(Cents, committed.Entry?.Cents);
        Assert.Equal(PaymentOutcome.Replayed, retry.Outcome);
        Assert.Equal(PaymentOutcome.Duplicate, duplicate.Outcome);
        Assert.Equal(PaymentOutcome.Duplicate, changedPayload.Outcome);
        Assert.Equal(committed.Entry, retry.Entry);
        Assert.All(new[] { committed, retry, duplicate, changedPayload }, result =>
        {
            Assert.Equal(1, result.LedgerCount);
            Assert.Equal(Truth.Satisfied, result.GoalEvidence.Value);
            Assert.Equal("simulated-ledger-payment", Assert.Single(result.GoalEvidence.CurrentObservationIds));
        });
        Assert.Equal(Truth.Satisfied, fixture.Plan(Cents).GoalEvidence.Value);
    }

    [Theory]
    [InlineData("approval", Truth.Unknown, "PaymentApproved")]
    [InlineData("approval", Truth.Unsatisfied, "PaymentApproved")]
    [InlineData("history", Truth.Unknown, "Unpaid")]
    [InlineData("history", Truth.Unsatisfied, "Unpaid")]
    [InlineData("amount", Truth.Unknown, "PaymentAmount")]
    [InlineData("amount", Truth.Unsatisfied, "PaymentAmount")]
    public void GuardFailsClosedWhenPaymentEvidenceIsInconclusiveOrNegative(
        string source, Truth value, string predicate)
    {
        var (fixture, _) = SetUp();
        var candidate = fixture.FindReceiptPaymentPlan(Cents);
        var facts = fixture.Facts;
        fixture.Facts = source switch
        {
            "approval" => facts with { Approval = facts.Approval! with { Value = value } },
            "history" => facts with { History = facts.History with { Value = value } },
            "amount" => facts with { Amount = facts.Amount! with { Value = value } },
            _ => throw new ArgumentException(nameof(source))
        };
        var result = fixture.Execute(candidate, "request");

        Assert.Equal(value, Assert.Single(result.Checks.Where(check => check.Condition.Predicate == predicate)).Value);
        Assert.Equal(PaymentOutcome.Blocked, result.Outcome);
        Assert.Equal(0, result.LedgerCount);
    }

    [Fact]
    public void PaymentRequiresFreshEvidenceForThePlannedAmount()
    {
        var (fixture, clock) = SetUp();
        var candidate = fixture.FindReceiptPaymentPlan(Cents);
        clock.Now = clock.Now.AddMinutes(1);
        fixture.Facts = PaymentFacts.At(clock.Now, Cents + 1);

        var changed = fixture.Execute(candidate, "request");
        Assert.Equal(PaymentOutcome.Blocked, changed.Outcome);
        Assert.Equal(Truth.Unknown, Assert.Single(changed.Checks.Where(check => check.Condition.Predicate == "PaymentAmount")).Value);
        Assert.Equal(0, changed.LedgerCount);
    }

    [Fact]
    public void ExpirationAtTheBoundaryBlocksAnOtherwiseValidPlan()
    {
        var (fixture, clock) = SetUp();
        var candidate = fixture.FindReceiptPaymentPlan(Cents);
        clock.Now = fixture.Facts.Approval!.ExpiresAt!.Value;

        var result = fixture.Execute(candidate, "request");
        Assert.Equal(PaymentOutcome.Blocked, result.Outcome);
        Assert.Equal("NotCurrent", Assert.Single(result.Checks.Where(check => check.Condition.Predicate == "PaymentApproved")).Basis);
        Assert.Equal(0, result.LedgerCount);
    }

    [Fact]
    public void ConcurrentRequestsCanCommitOnlyOnePayment()
    {
        var (fixture, _) = SetUp();
        var candidate = fixture.FindReceiptPaymentPlan(Cents);
        var outcomes = new ConcurrentBag<PaymentResult>();
        Parallel.Invoke(
            () => outcomes.Add(fixture.Execute(candidate, "first")),
            () => outcomes.Add(fixture.Execute(candidate, "second")));
        Assert.Single(outcomes, outcome => outcome.Outcome == PaymentOutcome.Committed);
        Assert.Single(outcomes, outcome => outcome.Outcome == PaymentOutcome.Duplicate);
        Assert.All(outcomes, outcome => Assert.Equal(1, outcome.LedgerCount));
    }

    private static (PaymentFixture Fixture, FixtureClock Clock) SetUp()
    {
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        return (new PaymentFixture(clock, PaymentFacts.At(clock.Now, Cents)), clock);
    }
}
