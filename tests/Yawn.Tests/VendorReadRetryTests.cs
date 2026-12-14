using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class VendorReadRetryTests
{
    private const long Cents = 12_500;
    private const string Key = "payment";

    [Fact]
    public void TransientFailureThenSuccessUsesTheNewObservationAtThePaymentGuard()
    {
        var (fixture, candidate, clock) = SetUp();

        var result = fixture.Execute(candidate, Key, new(3, [1]));

        Assert.Equal(PaymentOutcome.Committed, result.Outcome);
        Assert.Equal(1, result.LedgerCount);
        Assert.Equal(Truth.Satisfied, result.GoalEvidence.Value);
        Assert.Collection(result.VendorReads,
            failed =>
            {
                Assert.Equal(1, failed.Number);
                Assert.Null(failed.Observation);
            },
            successful =>
            {
                Assert.Equal(2, successful.Number);
                var read = Assert.IsType<Observation>(successful.Observation);
                Assert.Equal(clock.Now, read.ObservedAt);
                Assert.Equal(fixture.Facts.Authorization.ExpiresAt, read.ExpiresAt);
                Assert.Equal(Truth.Satisfied, read.Value);
                Assert.Equal(read.Id, Assert.Single(Authorization(result).EvidenceIds));
            });
        var replay = fixture.Execute(candidate, Key, new(3, [1, 2, 3]));
        Assert.Equal(PaymentOutcome.Replayed, replay.Outcome);
        Assert.Equal(1, replay.LedgerCount);
        Assert.Empty(replay.VendorReads);
    }

    [Fact]
    public void ExhaustionSuspendsEvenIfThePlanHadPositiveAuthorization()
    {
        var (fixture, candidate, _) = SetUp();
        var planned = Assert.Single(candidate.Nodes.Where(node => node.Condition.Predicate == "Authorized"));
        Assert.Equal(Truth.Satisfied, planned.CurrentEvidence.Value);

        var result = fixture.Execute(candidate, Key, new(2, [1, 2]));

        Assert.Equal(PaymentOutcome.Suspended, result.Outcome);
        Assert.Equal(new[] { 1, 2 }, result.VendorReads.Select(read => read.Number));
        Assert.All(result.VendorReads, read => Assert.Null(read.Observation));
        Assert.Equal(Truth.Unknown, Authorization(result).Value);
        Assert.Empty(Authorization(result).EvidenceIds);
        Assert.Null(result.Review);
        Assert.Null(result.Entry);
        Assert.Equal(0, result.LedgerCount);
        Assert.Equal(Truth.Unknown, fixture.Plan(Cents).GoalEvidence.Value);
    }

    [Theory]
    [InlineData(Truth.Unsatisfied)]
    [InlineData(Truth.Unknown)]
    public void SuccessfulReadOfNonAuthorizingEvidenceStopsWithoutRetrying(Truth status)
    {
        var (fixture, candidate, clock) = SetUp();
        var facts = fixture.Facts;
        fixture.Facts = facts with { Authorization = facts.Authorization with { Value = status, ObservedAt = clock.Now } };

        var result = fixture.Execute(candidate, Key, new(3, [2, 3]));

        var read = Assert.IsType<Observation>(Assert.Single(result.VendorReads).Observation);
        Assert.Equal(status, read.Value);
        Assert.Equal(status, Authorization(result).Value);
        Assert.Equal(read.Id, Assert.Single(Authorization(result).EvidenceIds));
        Assert.Equal(PaymentOutcome.Blocked, result.Outcome);
        Assert.Equal(0, result.LedgerCount);
    }

    [Fact]
    public void AReadCannotRenewExpiredAuthorization()
    {
        var (fixture, candidate, clock) = SetUp();
        var expired = fixture.Facts.Authorization;
        clock.Now = expired.ExpiresAt!.Value;
        fixture.Facts = PaymentFacts.At(clock.Now, Cents) with { Authorization = expired };

        var result = fixture.Execute(candidate, Key, new(3, []));

        Assert.Equal(Truth.Unknown, Assert.Single(result.VendorReads).Observation?.Value);
        Assert.Equal(PaymentOutcome.Blocked, result.Outcome);
        Assert.Equal(0, result.LedgerCount);
    }

    private static PaymentCheck Authorization(PaymentResult result) =>
        Assert.Single(result.Checks.Where(check => check.Condition.Predicate == "Authorized"));

    private static (PaymentFixture Fixture, PlanCandidate Candidate, FixtureClock Clock) SetUp()
    {
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var fixture = new PaymentFixture(clock, PaymentFacts.At(clock.Now, Cents));
        var candidate = fixture.FindReceiptPaymentPlan(Cents);
        clock.Now = clock.Now.AddMinutes(1);
        return (fixture, candidate, clock);
    }
}
