using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class PaymentRecoveryTests
{
    private const long Cents = 12_500;

    [Fact]
    public void MissingReceiptAfterPlanningFallsBackToLedgerAndPaysExactlyOnce()
    {
        var (fixture, planning) = LoseReceiptAfterPlanning();
        var receipt = PaymentFixture.FindPaymentCandidate(planning, InvoiceFixture.ReceiptRuleId);
        var priorReceipt = Assert.Single(receipt.Nodes.Where(node => node.Condition.Predicate == "ReceiptMatched"));
        Assert.Equal(Truth.Satisfied, priorReceipt.CurrentEvidence.Value);
        Assert.True(receipt.StructurallyResolved);

        var result = fixture.ExecuteWithRecovery(planning, "payment");
        var receiptReview = Assert.IsType<ReviewResult>(result.ReceiptAttempt.Review);
        var missing = Assert.Single(receiptReview.Prerequisites.Where(check => check.Condition.Predicate == "ReceiptMatched"));
        Assert.Equal(EvidenceStatus.Missing, missing.Evidence.Status);
        Assert.Equal(receiptReview.Producer.Id, receiptReview.InvalidatedNodeId);
        Assert.Equal(PaymentOutcome.Blocked, result.ReceiptAttempt.Outcome);
        Assert.Equal(0, result.ReceiptAttempt.LedgerCount);

        var ledger = Assert.IsType<PaymentResult>(result.LedgerAttempt);
        var ledgerReview = Assert.IsType<ReviewResult>(ledger.Review);
        Assert.Equal(InvoiceFixture.LedgerId, ledgerReview.Producer.ProducerId);
        Assert.True(ledgerReview.Verified);
        var match = Assert.Single(ledgerReview.Prerequisites.Where(check => check.Condition.Predicate == "LedgerMatched"));
        Assert.Equal("ledger-reconciliation", Assert.Single(match.Evidence.CurrentObservationIds));
        Assert.Equal(PaymentOutcome.Committed, ledger.Outcome);
        Assert.Equal(Cents, ledger.Entry?.Cents);
        Assert.Equal(Truth.Satisfied, ledger.GoalEvidence.Value);
        Assert.Equal(1, ledger.LedgerCount);
        Assert.Equal(PaymentOutcome.Replayed, fixture.ExecuteWithRecovery(planning, "payment").ReceiptAttempt.Outcome);
    }

    [Fact]
    public void SuspensionBlocksRecoveryAndNeitherCandidateCanPay()
    {
        var (fixture, planning) = LoseReceiptAfterPlanning();
        var facts = fixture.Facts;
        fixture.Facts = facts with { Authorization = facts.Authorization with { Value = Truth.Unsatisfied } };

        var result = fixture.ExecuteWithRecovery(planning, "payment");
        Assert.Equal(PaymentOutcome.Blocked, result.ReceiptAttempt.Outcome);
        Assert.Null(result.LedgerAttempt);
        Assert.Equal(0, result.ReceiptAttempt.LedgerCount);

        var ledger = PaymentFixture.FindPaymentCandidate(planning, InvoiceFixture.LedgerId);
        var direct = fixture.Execute(ledger, "payment");
        Assert.Equal(PaymentOutcome.Blocked, direct.Outcome);
        Assert.Equal(0, direct.LedgerCount);
        Assert.Equal(Truth.Unsatisfied, Assert.Single(direct.Checks.Where(check => check.Condition.Predicate == "Authorized")).Value);
        Assert.Equal(Truth.Unknown, direct.GoalEvidence.Value);
    }

    [Theory]
    [InlineData(null, EvidenceStatus.Inconclusive, Truth.Unknown)]
    [InlineData(Cents + 1, EvidenceStatus.Supported, Truth.Unsatisfied)]
    [InlineData(Cents, EvidenceStatus.NotCurrent, Truth.Unknown)]
    public void LedgerFallbackCannotPayWithoutFreshMatchingEvidence(long? ledgerCents, EvidenceStatus status, Truth truth)
    {
        var (fixture, planning) = LoseReceiptAfterPlanning();
        var facts = fixture.Facts;
        fixture.Facts = facts with
        {
            Reconciliation = facts.Reconciliation with
            {
                LedgerCents = ledgerCents,
                ReadAt = status == EvidenceStatus.NotCurrent ? facts.Reconciliation.ReadAt.AddHours(-1) :
                    facts.Reconciliation.ReadAt
            }
        };

        var result = fixture.ExecuteWithRecovery(planning, "payment");
        var ledger = Assert.IsType<PaymentResult>(result.LedgerAttempt);
        var ledgerReview = Assert.IsType<ReviewResult>(ledger.Review);
        var match = Assert.Single(ledgerReview.Prerequisites.Where(check => check.Condition.Predicate == "LedgerMatched"));
        Assert.Equal(status, match.Evidence.Status);
        Assert.Equal(truth, match.Evidence.Value);
        Assert.Equal(PaymentOutcome.Blocked, ledger.Outcome);
        Assert.Equal(0, ledger.LedgerCount);
    }

    private static (PaymentFixture Fixture, PlanningResult Planning) LoseReceiptAfterPlanning()
    {
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var fixture = new PaymentFixture(clock, PaymentFacts.At(clock.Now, Cents));
        var planning = fixture.Plan(Cents);
        clock.Now = clock.Now.AddMinutes(1);
        fixture.Facts = fixture.Facts with { ReceiptAvailable = false };
        return (fixture, planning);
    }
}
