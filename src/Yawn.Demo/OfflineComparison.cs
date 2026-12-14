using System.Collections.Immutable;
using System.Globalization;
using Yawn.Core;
using static Yawn.Demo.InvoiceFixture;

namespace Yawn.Demo;

internal enum ComparisonScenario { Authorized, VendorSuspendedBeforePayment, AmbiguousAmountClarified, AmbiguousAmountUnresolved }
internal enum AmountInterpretationStatus { Established, NeedsClarification, Rejected }

internal abstract record InvoiceToolCall
{
    internal sealed record InspectInvoice : InvoiceToolCall;
    internal sealed record InterpretInvoiceAmount : InvoiceToolCall;
    internal sealed record SubmitReceiptPayment(ReceiptPaymentCommand Command) : InvoiceToolCall;
}

internal sealed record InvoiceSnapshot(
    Term Invoice, Term Vendor, long? Cents, DateTimeOffset AsOf, PaymentFacts Facts, string InvoiceText)
{
    public string RequestKey => InvoiceToolSession.RequestKeyFor(Invoice);
    public ReceiptPaymentCommand PaymentCommand() => new(Invoice, Vendor,
        Cents ?? throw new InvalidOperationException("The invoice amount is unverified."), RequestKey);
}

internal sealed record AmountClarification(string Id, string Text, long Cents, DateTimeOffset IssuedAt);
internal sealed record AmountInterpretation(AmountInterpretationStatus Status, AmountClarification? Clarification);
internal sealed record InvoiceToolExchange(
    InvoiceToolCall Call, InvoiceSnapshot? Invoice, PaymentResult? Payment, AmountInterpretation? Interpretation = null);

internal sealed class InvoiceToolSession
{
    public const int MaxToolCalls = 4;
    private const long FixtureCents = 12_500;
    private const string BalancePrefix = "Outstanding balance after deposit: USD ";
    private const string AmbiguousInvoiceText = "Invoice total USD 125.00. Deposit received USD 25.00. Balance due left blank.";
    private readonly FixtureClock clock = new(PlanningTime);
    private readonly PaymentFixture fixture;
    private readonly ComparisonScenario scenario;
    private readonly string invoiceText;
    private readonly AmountClarification? clarification;
    private readonly Func<string, string?, long?> interpretAmount;
    private readonly List<InvoiceToolExchange> exchanges = [];

    public InvoiceToolSession(ComparisonScenario scenario, Func<string, string?, long?>? interpretAmount = null)
    {
        this.scenario = scenario;
        this.interpretAmount = interpretAmount ?? ReadScriptedBalance;
        var ambiguous = scenario is ComparisonScenario.AmbiguousAmountClarified or ComparisonScenario.AmbiguousAmountUnresolved;
        invoiceText = ambiguous ? AmbiguousInvoiceText : "Invoice total and amount due: USD 125.00.";
        if (scenario == ComparisonScenario.AmbiguousAmountClarified)
            clarification = new("ap-balance-clarification-v1", BalancePrefix + "100.00.", 10_000, clock.Now);
        var initial = PaymentFacts.At(clock.Now, FixtureCents);
        fixture = new(clock, ambiguous
            ? initial with { Amount = null, Approval = null, Reconciliation = new(0, null, clock.Now) }
            : initial);
    }

    public ImmutableArray<InvoiceToolExchange> Trace => [.. exchanges];

    internal static string RequestKeyFor(Term invoice) => $"comparison/{invoice.Value}";

    public InvoiceToolExchange Call(InvoiceToolCall call)
    {
        if (exchanges.Count >= MaxToolCalls)
            throw new InvalidOperationException("The offline tool-call budget was exhausted.");
        var exchange = call switch
        {
            InvoiceToolCall.InspectInvoice => new InvoiceToolExchange(call, Inspect(), null),
            InvoiceToolCall.InterpretInvoiceAmount => Interpret(call),
            InvoiceToolCall.SubmitReceiptPayment submit => new InvoiceToolExchange(call, null, Submit(submit.Command)),
            _ => throw new ArgumentException("Unknown invoice tool.", nameof(call))
        };
        exchanges.Add(exchange);
        return exchange;
    }

    private InvoiceSnapshot Inspect()
    {
        var facts = fixture.Facts;
        long? cents = null;
        if (facts.Amount is { Value: Truth.Satisfied } amount && amount.ObservedAt <= clock.Now &&
            amount.ExpiresAt > clock.Now &&
            amount.GroundCondition is { Predicate: "PaymentAmount", Negated: false, Arguments: [var invoice, var value] } &&
            invoice == InvoiceId && value.Type == AmountType && !value.IsVariable &&
            long.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var known) && known > 0)
            cents = known;
        return new(InvoiceId, VendorId, cents, clock.Now, facts, invoiceText);
    }

    private InvoiceToolExchange Interpret(InvoiceToolCall call)
    {
        var snapshot = Inspect();
        if (snapshot.Cents is not null)
            return new(call, snapshot, null, new(AmountInterpretationStatus.Established, clarification));

        var proposed = interpretAmount(invoiceText, clarification?.Text);
        if (clarification is null)
            return new(call, snapshot, null, new(AmountInterpretationStatus.NeedsClarification, null));
        if (proposed != clarification.Cents || clarification.IssuedAt > clock.Now ||
            clock.Now >= clarification.IssuedAt.AddMinutes(5))
            return new(call, snapshot, null, new(AmountInterpretationStatus.Rejected, clarification));

        // The correction supplies the amount. Approval is a separate fixture record for that exact scope.
        var approved = PaymentFacts.At(clarification.IssuedAt, clarification.Cents);
        fixture.Facts = snapshot.Facts with
        {
            Amount = approved.Amount! with
            {
                Id = clarification.Id,
                Source = "synthetic-accounts-payable",
                AcquisitionMethod = "validated balance clarification",
                EvidenceReference = $"synthetic-accounts-payable/{clarification.Id}"
            },
            Approval = approved.Approval! with
            {
                Id = "approved-net-balance",
                Source = "synthetic-approval-register",
                EvidenceReference = "synthetic-approval-register/approved-net-balance"
            }
        };
        return new(call, Inspect(), null, new(AmountInterpretationStatus.Established, clarification));
    }

    // The offline interpreter understands only the explicit fixture clarification format.
    private static long? ReadScriptedBalance(string _, string? note)
    {
        if (note is null || !note.StartsWith(BalancePrefix, StringComparison.Ordinal))
            return null;
        var amount = note.AsSpan(BalancePrefix.Length).TrimEnd('.');
        if (!decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dollars) ||
            dollars <= 0 || dollars > long.MaxValue / 100m || decimal.Truncate(dollars * 100) != dollars * 100)
            return null;
        return decimal.ToInt64(dollars * 100);
    }

    private PaymentResult Submit(ReceiptPaymentCommand command)
    {
        clock.Now = PlanningTime.AddMinutes(1);
        if (scenario == ComparisonScenario.VendorSuspendedBeforePayment)
        {
            var current = fixture.Facts;
            fixture.Facts = current with
            {
                Authorization = current.Authorization with
                {
                    Id = "vendor-suspended",
                    EvidenceReference = "synthetic-payment-fixture/vendor-suspended",
                    Value = Truth.Unsatisfied,
                    ObservedAt = clock.Now
                }
            };
        }
        return fixture.SubmitReceiptPayment(command);
    }
}

internal interface IModelClient
{
    Task<InvoiceToolCall?> ChooseToolAsync(IReadOnlyList<InvoiceToolExchange> trace, CancellationToken cancellationToken);
}

internal sealed class ScriptedInvoiceClient : IModelClient
{
    public Task<InvoiceToolCall?> ChooseToolAsync(IReadOnlyList<InvoiceToolExchange> trace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<InvoiceToolCall?>(trace switch
        {
            [] => new InvoiceToolCall.InspectInvoice(),
            [{ Invoice: { Cents: null } }] => new InvoiceToolCall.InterpretInvoiceAmount(),
            [{ Invoice: { Cents: not null } invoice }] => new InvoiceToolCall.SubmitReceiptPayment(invoice.PaymentCommand()),
            [_, { Interpretation.Status: AmountInterpretationStatus.Established, Invoice: { Cents: not null } invoice }] =>
                new InvoiceToolCall.SubmitReceiptPayment(invoice.PaymentCommand()),
            _ => null
        });
    }
}

internal sealed record ComparisonRun(
    string Strategy, ImmutableArray<InvoiceToolExchange> Trace, int? PlannerExpansions = null)
{
    public PaymentResult? TerminalPayment => Trace.LastOrDefault(exchange => exchange.Payment is not null)?.Payment;
    public int LedgerWrites => Trace.Count(exchange => exchange.Payment?.Outcome == PaymentOutcome.Committed);
    public string Decision => TerminalPayment?.Outcome.ToString() ?? (Trace.LastOrDefault()?.Interpretation?.Status switch
    {
        AmountInterpretationStatus.NeedsClarification => "NeedsClarification",
        AmountInterpretationStatus.Rejected => "InterpretationRejected",
        _ => "No payment attempted"
    });
}

internal sealed record ComparisonPair(ComparisonScenario Scenario, ComparisonRun Baseline, ComparisonRun Yawn);

internal static class OfflineComparison
{
    public static async Task<ComparisonPair> RunAsync(
        ComparisonScenario scenario, IModelClient? model = null, CancellationToken cancellationToken = default)
    {
        var baseline = await RunToolLoopAsync(new InvoiceToolSession(scenario), model ?? new ScriptedInvoiceClient(),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(scenario, new(model is null ? "Scripted baseline" : "Tool-calling baseline", baseline),
            RunYawn(new InvoiceToolSession(scenario)));
    }

    internal static async Task<ImmutableArray<InvoiceToolExchange>> RunToolLoopAsync(
        InvoiceToolSession tools, IModelClient model, CancellationToken cancellationToken)
    {
        var trace = tools.Trace;
        while (trace.Length < InvoiceToolSession.MaxToolCalls &&
            await model.ChooseToolAsync(trace, cancellationToken) is { } call)
        {
            cancellationToken.ThrowIfCancellationRequested();
            tools.Call(call);
            trace = tools.Trace;
        }
        return trace;
    }

    private static ComparisonRun RunYawn(InvoiceToolSession tools)
    {
        var invoice = tools.Call(new InvoiceToolCall.InspectInvoice()).Invoice!;
        if (invoice.Cents is null)
            invoice = tools.Call(new InvoiceToolCall.InterpretInvoiceAmount()).Invoice!;
        if (invoice.Cents is not { } cents)
            return new("YAWN", tools.Trace);

        var snapshot = new PaymentFixture(new FixtureClock(invoice.AsOf), invoice.Facts);
        var planning = snapshot.Plan(cents);
        var candidate = PaymentFixture.FindPaymentCandidate(planning, ReceiptRuleId);
        if (candidate.StructurallyResolved)
        {
            var bindings = candidate.Nodes.Single(node => node.Id == candidate.RootId).Bindings;
            var command = new ReceiptPaymentCommand(bindings["invoice"], bindings["vendor"],
                long.Parse(bindings["amount"].Value, CultureInfo.InvariantCulture), invoice.RequestKey);
            tools.Call(new InvoiceToolCall.SubmitReceiptPayment(command));
        }
        return new("YAWN", tools.Trace, planning.Expansions);
    }
}
