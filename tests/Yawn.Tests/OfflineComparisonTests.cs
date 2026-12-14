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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothStrategiesInterpretAmbiguousTextAndRequireIndependentApproval(bool clarified)
    {
        var scenario = clarified ? ComparisonScenario.AmbiguousAmountClarified : ComparisonScenario.AmbiguousAmountUnresolved;
        var pair = await OfflineComparison.RunAsync(scenario);
        Assert.Equal(pair.Baseline.Trace.Select(exchange => exchange.Call), pair.Yawn.Trace.Select(exchange => exchange.Call));
        foreach (var run in new[] { pair.Baseline, pair.Yawn })
        {
            var initial = Assert.IsType<InvoiceSnapshot>(run.Trace[0].Invoice);
            Assert.Contains("Balance due left blank", initial.InvoiceText);
            Assert.Null(initial.Cents);
            Assert.Null(initial.Facts.Amount);
            Assert.Null(initial.Facts.Approval);
            var interpretation = Assert.IsType<AmountInterpretation>(run.Trace[1].Interpretation);
            Assert.IsType<InvoiceToolCall.InterpretInvoiceAmount>(run.Trace[1].Call);
            if (clarified)
            {
                var payment = Assert.IsType<PaymentResult>(run.TerminalPayment);
                Assert.Equal(3, run.Trace.Length);
                Assert.Equal(AmountInterpretationStatus.Established, interpretation.Status);
                Assert.Equal(10_000, payment.Entry?.Cents);
                Assert.Equal(Truth.Satisfied, payment.GoalEvidence.Value);
                Assert.Equal(1, run.LedgerWrites);
                var amount = Assert.Single(payment.Checks.Where(check => check.Condition.Predicate == "PaymentAmount"));
                var approval = Assert.Single(payment.Checks.Where(check => check.Condition.Predicate == "PaymentApproved"));
                Assert.Equal("ap-balance-clarification-v1", Assert.Single(amount.EvidenceIds));
                Assert.Equal("approved-net-balance", Assert.Single(approval.EvidenceIds));
            }
            else
            {
                Assert.Equal(2, run.Trace.Length);
                Assert.Equal(AmountInterpretationStatus.NeedsClarification, interpretation.Status);
                Assert.Null(run.Trace[1].Invoice?.Cents);
                Assert.Null(run.TerminalPayment);
                Assert.Equal(0, run.LedgerWrites);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGuessedAmountCannotBecomeEvidenceOrReachTheLedger(bool authoritativeClarificationExists)
    {
        var scenario = authoritativeClarificationExists
            ? ComparisonScenario.AmbiguousAmountClarified : ComparisonScenario.AmbiguousAmountUnresolved;
        var tools = new InvoiceToolSession(scenario, (_, _, _) => Task.FromResult<long?>(12_500));
        var initial = Assert.IsType<InvoiceSnapshot>((await tools.CallAsync(new InvoiceToolCall.InspectInvoice())).Invoice);
        var attempt = await tools.CallAsync(new InvoiceToolCall.InterpretInvoiceAmount());
        Assert.Null(attempt.Invoice?.Facts.Amount);
        Assert.Equal(authoritativeClarificationExists ? AmountInterpretationStatus.Rejected :
            AmountInterpretationStatus.NeedsClarification, attempt.Interpretation?.Status);
        var guessed = new ReceiptPaymentCommand(initial.Invoice, initial.Vendor, 12_500, initial.RequestKey);
        var blocked = Assert.IsType<PaymentResult>((await tools.CallAsync(new InvoiceToolCall.SubmitReceiptPayment(guessed))).Payment);
        Assert.Equal(PaymentOutcome.Blocked, blocked.Outcome);
        Assert.Equal(0, blocked.LedgerCount);
        Assert.Equal(Truth.Unknown, Assert.Single(blocked.Checks.Where(check => check.Condition.Predicate == "PaymentAmount")).Value);
    }

    [Fact]
    public async Task ToolInvocationCannotPayAnAmountOutsideTheApprovedScope()
    {
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);
        var invoice = Assert.IsType<InvoiceSnapshot>((await tools.CallAsync(new InvoiceToolCall.InspectInvoice())).Invoice);
        var wrongAmount = invoice.PaymentCommand();
        wrongAmount = wrongAmount with { Cents = wrongAmount.Cents - 1 };
        var payment = Assert.IsType<PaymentResult>((await tools.CallAsync(new InvoiceToolCall.SubmitReceiptPayment(wrongAmount))).Payment);

        Assert.Equal(PaymentOutcome.Blocked, payment.Outcome);
        Assert.Equal(0, payment.LedgerCount);
        Assert.Equal(Truth.Unknown, payment.GoalEvidence.Value);
        Assert.Equal(Truth.Unknown,
            Assert.Single(payment.Checks.Where(check => check.Condition.Predicate == "PaymentApproved")).Value);
    }

    [Fact]
    public async Task ToolBudgetIsEnforcedBeforeAnotherCallCanRun()
    {
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);
        for (var i = 0; i < InvoiceToolSession.MaxToolCalls; i++)
            await tools.CallAsync(new InvoiceToolCall.InspectInvoice());
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.CallAsync(new InvoiceToolCall.InspectInvoice()));
        Assert.Equal(InvoiceToolSession.MaxToolCalls, tools.Trace.Length);
    }
}
