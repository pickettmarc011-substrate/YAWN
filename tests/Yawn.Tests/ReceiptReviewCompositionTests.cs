using Yawn.Core;
using Yawn.Demo;
using static Yawn.Demo.InvoiceFixture;

namespace Yawn.Tests;

public sealed class ReceiptReviewCompositionTests
{
    [Theory]
    [InlineData(false, Truth.Satisfied, true, 1)]
    [InlineData(false, Truth.Unsatisfied, false, 1)]
    [InlineData(true, Truth.Satisfied, false, 0)]
    public void CompositeMatchesExpandedReceiptPlan(bool missingReceipt, Truth status, bool verified, int expectedReads)
    {
        var plain = new InvoiceFixture(missingReceipt);
        var composite = new InvoiceFixture(missingReceipt, includeComposite: true);
        var plainReads = 0;
        var compositeReads = 0;
        var expanded = plain.Executor.Execute(plain.FindReceiptPlan(), _ =>
        {
            plainReads++;
            return status;
        });
        var candidate = composite.FindReviewPlan(ReceiptCompositeId);
        var bundled = composite.Executor.Execute(candidate, _ =>
        {
            compositeReads++;
            return status;
        });

        Assert.Equal(expectedReads, plainReads);
        Assert.Equal(plainReads, compositeReads);
        Assert.Equal(verified, expanded.Verified);
        Assert.Equal(expanded.Verified, bundled.Verified);
        Assert.Equal(expanded.Requirements, bundled.Requirements);
        Assert.Equal(expanded.VendorObservation?.Value, bundled.VendorObservation?.Value);
        Assert.Equal(expanded.Prerequisites.OrderBy(check => check.Condition.Predicate)
                .Select(check => (check.Condition, check.Evidence.Value, check.Evidence.Status)),
            bundled.Prerequisites.OrderBy(check => check.Condition.Predicate)
                .Select(check => (check.Condition, check.Evidence.Value, check.Evidence.Status)));

        var trace = Assert.IsType<ReviewExpansion>(bundled.Expansion);
        Assert.Equal(CapabilityKind.Composite, trace.Composite.CapabilityKind);
        Assert.Equal(candidate.RootId, trace.Composite.Id);
        Assert.Equal(VendorCheckId, trace.Observer.ProducerId);
        Assert.Equal(VendorCheck.Version, trace.Observer.ProducerVersion);
        Assert.Equal(VendorId, trace.Observer.Bindings["vendor"]);
        Assert.Equal(ReceiptRuleId, bundled.Producer.ProducerId);
        Assert.Equal(ReceiptRule.Version, bundled.Producer.ProducerVersion);
        Assert.Contains(trace.Observer.Id, bundled.Producer.Dependencies);
        Assert.Equal(composite.Goal, bundled.Producer.Condition);
        Assert.Equal(Truth.Unknown, composite.Evaluator.Evaluate(composite.Goal).Value);
        Assert.Equal(verified, composite.Executor.Verify(candidate).Verified);
    }

    [Theory]
    [InlineData(Truth.Satisfied, true)]
    [InlineData(Truth.Unsatisfied, false)]
    public void ExistingDecisiveEvidenceIsUsedWithoutAnExtraRead(Truth status, bool verified)
    {
        var evidence = new Observation("current-vendor", new("Authorized", [VendorId]), status,
            "fixture", "register snapshot", PlanningTime, PlanningTime.AddMinutes(5), "fixture/current-vendor");
        var fixture = new InvoiceFixture(missingReceipt: false, additionalEvidence: [evidence], includeComposite: true);
        var candidate = fixture.FindReviewPlan(ReceiptCompositeId);

        var result = fixture.Executor.Execute(candidate, _ => throw new InvalidOperationException("Unexpected vendor read."));

        Assert.Equal(verified, result.Verified);
        Assert.Null(result.VendorObservation);
        var authorization = Assert.Single(result.Prerequisites.Where(check => check.Condition.Predicate == "Authorized"));
        Assert.Equal(status, authorization.Evidence.Value);
        Assert.Equal("current-vendor", Assert.Single(authorization.Evidence.CurrentObservationIds));
    }

    [Fact]
    public void CompositionRejectsRecursiveOrActChildren()
    {
        Assert.Throws<ArgumentException>(() => new ReceiptReviewComposition(ReceiptComposite, ReceiptComposite, ReceiptRule));
        Assert.Throws<ArgumentException>(() => new ReceiptReviewComposition(ReceiptComposite,
            VendorCheck with { Id = ReceiptComposite.Id }, ReceiptRule));
        Assert.Throws<ArgumentException>(() => new ReceiptReviewComposition(ReceiptComposite,
            VendorCheck with { Kind = CapabilityKind.Act }, ReceiptRule));
    }

    [Fact]
    public void CompositionRejectsHiddenPrerequisitesUnmappedBindingsAndUnsupportedEffects()
    {
        Assert.Throws<ArgumentException>(() => new ReceiptReviewComposition(
            ReceiptComposite with { Requires = [ReceiptComposite.Requires[0]] }, VendorCheck, ReceiptRule));
        Assert.Throws<ArgumentException>(() => new ReceiptReviewComposition(ReceiptComposite,
            VendorCheck with { Parameters = [new("other", Vendor)] }, ReceiptRule));
        Assert.Throws<ArgumentException>(() => new ReceiptReviewComposition(
            ReceiptComposite with { PossibleEffects = PaymentContract.PossibleEffects }, VendorCheck, ReceiptRule));
    }
}
