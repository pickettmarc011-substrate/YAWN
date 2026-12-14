using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class ReceiptReviewExecutorTests
{
    [Fact]
    public void SameCandidateVerifiesOrStopsBasedOnTheVendorObservation()
    {
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var authorized = new InvoiceFixture(missingReceipt: false, clock);
        var suspended = new InvoiceFixture(missingReceipt: false, clock);
        var candidate = authorized.FindReceiptPlan();
        clock.Now = clock.Now.AddMinutes(1);

        Term? queried = null;
        var success = authorized.Executor.Execute(candidate, vendor =>
        {
            queried = vendor;
            return Truth.Satisfied;
        });
        var stopped = suspended.Executor.Execute(candidate, _ => Truth.Unsatisfied);

        Assert.Equal(Term.Constant("vendor", "V-7"), queried);
        Assert.True(success.Verified);
        Assert.Null(success.InvalidatedNodeId);
        Assert.Equal(InvoiceFixture.ReceiptRuleId, success.Producer.ProducerId);
        Assert.Equal(1, success.Producer.ProducerVersion);
        Assert.Equal(success.Producer, stopped.Producer);
        Assert.Equal(clock.Now, success.VendorObservation?.ObservedAt);
        Assert.Equal(Truth.Unsatisfied, stopped.VendorObservation?.Value);
        Assert.False(stopped.Verified);
        Assert.Equal(candidate.RootId, stopped.InvalidatedNodeId);
        Assert.Equal(Truth.Unsatisfied, stopped.Requirements);
        var authorization = Assert.Single(stopped.Prerequisites.Where(check => check.Condition.Predicate == "Authorized"));
        Assert.Equal(Truth.Unsatisfied, authorization.Evidence.Value);
        Assert.Equal(stopped.VendorObservation!.Id, Assert.Single(authorization.Evidence.CurrentObservationIds));
        Assert.Equal(Truth.Unknown, suspended.Evaluator.Evaluate(suspended.Goal).Value);
    }

    [Fact]
    public void VerificationExpiresAtTheAuthorizationBoundary()
    {
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var fixture = new InvoiceFixture(missingReceipt: false, clock);
        var candidate = fixture.FindReceiptPlan();
        var review = fixture.Executor.Execute(candidate, _ => Truth.Satisfied);
        Assert.True(review.Verified);
        var expiresAt = review.VendorObservation!.ExpiresAt!.Value;

        clock.Now = expiresAt.AddTicks(-1);
        Assert.True(fixture.Executor.Verify(candidate).Verified);
        clock.Now = expiresAt;
        var stale = fixture.Executor.Verify(candidate);
        Assert.False(stale.Verified);
        Assert.Equal(candidate.RootId, stale.InvalidatedNodeId);
        Assert.Equal(Truth.Unknown, stale.Requirements);
        Assert.Equal(Truth.Unknown, fixture.Evaluator.Evaluate(fixture.Goal).Value);
    }

    [Theory]
    [InlineData(false, Truth.Unknown)]
    [InlineData(true, Truth.Satisfied)]
    public void InconclusiveAuthorizationOrMissingReceiptLeavesReviewUnverified(bool missingReceipt, Truth vendorResponse)
    {
        var fixture = new InvoiceFixture(missingReceipt);
        var candidate = fixture.FindReceiptPlan();
        var result = fixture.Executor.Execute(candidate, _ => vendorResponse);

        Assert.False(result.Verified);
        Assert.Equal(Truth.Unknown, result.Requirements);
        Assert.Equal(candidate.RootId, result.InvalidatedNodeId);
    }
}
