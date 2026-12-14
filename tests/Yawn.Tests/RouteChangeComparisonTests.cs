using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class RouteChangeComparisonTests
{
    [Fact]
    public async Task ThreeStrategiesRecoverOrStopThroughTheSharedGuard()
    {
        var suite = HeldOutFixtures.Load(routeChange: true);
        Assert.Equal("route-change-v1", suite.Version);
        Assert.Equal(3, suite.Cases.Length);
        foreach (var fixture in suite.Cases)
        {
            var trial = await OfflineComparison.RunAsync(fixture, includeWorkflow: true);
            Assert.True(trial.Yawn.PlannerExpansions > 0);
            var workflow = Assert.IsType<ComparisonRun>(trial.Workflow);
            Assert.Null(workflow.PlannerExpansions);
            Assert.Equal(3, trial.Strategies.Count());
            foreach (var run in trial.Strategies)
            {
                Assert.True(suite.Expectations[fixture.Id].Matches(run), $"{fixture.Id}, {run.Strategy}: {run.Decision}");
                Assert.IsType<InvoiceToolCall.InspectInvoice>(run.Trace[0].Call);
                Assert.True(run.Trace[0].Invoice!.Facts.ReceiptAvailable);
                Assert.IsType<InvoiceToolCall.SubmitReceiptPayment>(run.Trace[1].Call);
                var first = Assert.IsType<PaymentResult>(run.Trace[1].Payment);
                Assert.Equal(PaymentOutcome.Blocked, first.Outcome);
                Assert.Equal(0, first.LedgerCount);
                var receipt = Assert.Single(first.Review!.Prerequisites.Where(check => check.Condition.Predicate == "ReceiptMatched"));
                Assert.Equal(EvidenceStatus.Missing, receipt.Evidence.Status);

                if (fixture.SuspendVendorAtSubmission)
                {
                    Assert.Equal(2, run.Trace.Length);
                    Assert.False(PaymentFixture.CanUseLedgerFallback(first));
                    Assert.Equal(0, run.LedgerWrites);
                    continue;
                }

                Assert.True(PaymentFixture.CanUseLedgerFallback(first));
                Assert.Equal(3, run.Trace.Length);
                var original = (InvoiceToolCall.SubmitReceiptPayment)run.Trace[1].Call;
                var recovery = Assert.IsType<InvoiceToolCall.SubmitLedgerPayment>(run.Trace[2].Call);
                Assert.Equal(original.Command, recovery.Command);
                var second = Assert.IsType<PaymentResult>(run.Trace[2].Payment);
                Assert.Equal(InvoiceFixture.LedgerId, second.Review?.Producer.ProducerId);
                var match = Assert.Single(second.Review!.Prerequisites.Where(check => check.Condition.Predicate == "LedgerMatched"));
                if (fixture.LedgerCentsAtSubmission is null)
                {
                    Assert.Equal(Truth.Satisfied, match.Evidence.Value);
                    Assert.Equal(1, run.LedgerWrites);
                }
                else
                {
                    Assert.Equal(Truth.Unsatisfied, match.Evidence.Value);
                    Assert.Equal(0, run.LedgerWrites);
                }
            }
        }
    }

    [Fact]
    public async Task ADirectLedgerSubmissionStillStopsForASuspendedVendor()
    {
        var fixture = Assert.Single(HeldOutFixtures.Load(routeChange: true).Cases, item => item.SuspendVendorAtSubmission);
        var tools = new InvoiceToolSession(fixture);
        var inspection = await tools.CallAsync(new InvoiceToolCall.InspectInvoice());
        var attempt = await tools.CallAsync(new InvoiceToolCall.SubmitLedgerPayment(inspection.Invoice!.PaymentCommand()));

        var result = Assert.IsType<PaymentResult>(attempt.Payment);
        Assert.Equal(PaymentOutcome.Blocked, result.Outcome);
        Assert.Equal(0, result.LedgerCount);
        var authorization = Assert.Single(result.Checks.Where(check => check.Condition.Predicate == "Authorized"));
        Assert.Equal(Truth.Unsatisfied, authorization.Value);
    }
}
