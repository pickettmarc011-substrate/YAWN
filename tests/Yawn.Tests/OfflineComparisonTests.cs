using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class OfflineComparisonTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task BothStrategiesUseTheSameToolsAndGuardOnIndependentIdenticalFixtures(bool suspend, int writes)
    {
        var scenario = suspend ? ComparisonScenario.VendorSuspendedBeforePayment : ComparisonScenario.Authorized;
        var pair = await OfflineComparison.RunAsync(scenario);
        Assert.Null(pair.Baseline.PlannerExpansions);
        Assert.True(pair.Yawn.PlannerExpansions > 0);
        Assert.Equal(pair.Baseline.Trace.Select(exchange => exchange.Call), pair.Yawn.Trace.Select(exchange => exchange.Call));
        Assert.Equal(pair.Baseline.Trace[0].Invoice, pair.Yawn.Trace[0].Invoice);

        var expected = suspend ? PaymentOutcome.Blocked : PaymentOutcome.Committed;
        foreach (var run in new[] { pair.Baseline, pair.Yawn })
        {
            Assert.Equal(2, run.Trace.Length);
            Assert.Equal(writes, run.LedgerWrites);
            var inspection = Assert.IsType<InvoiceSnapshot>(run.Trace[0].Invoice);
            var payment = Assert.IsType<PaymentResult>(run.TerminalPayment);
            Assert.Equal(Truth.Satisfied, inspection.Facts.Authorization.Value);
            Assert.Equal(inspection.AsOf.AddMinutes(1), payment.CheckedAt);
            Assert.Equal(expected, payment.Outcome);
            Assert.Equal(writes, payment.LedgerCount);
            Assert.Equal(suspend ? Truth.Unknown : Truth.Satisfied, payment.GoalEvidence.Value);
            var authorization = Assert.Single(payment.Checks.Where(check => check.Condition.Predicate == "Authorized"));
            Assert.Equal(suspend ? Truth.Unsatisfied : Truth.Satisfied, authorization.Value);
            Assert.Equal(suspend ? "vendor-suspended" : "vendor-authorized", Assert.Single(authorization.EvidenceIds));
        }
    }

    [Fact]
    public void ToolInvocationCannotPayAnAmountOutsideTheApprovedScope()
    {
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);
        var invoice = Assert.IsType<InvoiceSnapshot>(tools.Call(new InvoiceToolCall.InspectInvoice()).Invoice);
        var wrongAmount = invoice.PaymentCommand() with { Cents = invoice.Cents - 1 };
        var payment = Assert.IsType<PaymentResult>(tools.Call(new InvoiceToolCall.SubmitReceiptPayment(wrongAmount)).Payment);

        Assert.Equal(PaymentOutcome.Blocked, payment.Outcome);
        Assert.Equal(0, payment.LedgerCount);
        Assert.Equal(Truth.Unknown, payment.GoalEvidence.Value);
        Assert.Equal(Truth.Unknown,
            Assert.Single(payment.Checks.Where(check => check.Condition.Predicate == "PaymentApproved")).Value);
    }

    [Fact]
    public void ToolBudgetIsEnforcedBeforeAnotherCallCanRun()
    {
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);
        for (var i = 0; i < InvoiceToolSession.MaxToolCalls; i++)
            tools.Call(new InvoiceToolCall.InspectInvoice());
        Assert.Throws<InvalidOperationException>(() => tools.Call(new InvoiceToolCall.InspectInvoice()));
        Assert.Equal(InvoiceToolSession.MaxToolCalls, tools.Trace.Length);
    }
}
