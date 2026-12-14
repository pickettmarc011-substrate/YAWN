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
    internal sealed record SubmitReceiptPayment(InvoicePaymentCommand Command) : InvoiceToolCall;
    internal sealed record SubmitLedgerPayment(InvoicePaymentCommand Command) : InvoiceToolCall;
}

internal sealed record InvoiceSnapshot(
    Term Invoice, Term Vendor, long? Cents, DateTimeOffset AsOf, PaymentFacts Facts, string InvoiceText)
{
    public string RequestKey => InvoiceToolSession.RequestKeyFor(Invoice);
    public InvoicePaymentCommand PaymentCommand() => new(Invoice, Vendor,
        Cents ?? throw new InvalidOperationException("The invoice amount is unverified."), RequestKey);

    public Observation LedgerMatch => Facts.Reconciliation.Observe(Facts.Amount);
}

internal sealed record AmountClarification(string Id, string Text, long Cents, DateTimeOffset IssuedAt);
internal sealed record AmountInterpretation(AmountInterpretationStatus Status, AmountClarification? Clarification);
internal sealed record InvoiceToolExchange(
    InvoiceToolCall Call, InvoiceSnapshot? Invoice, PaymentResult? Payment, AmountInterpretation? Interpretation = null);

internal sealed class InvoiceToolSession
{
    public const int MaxToolCalls = 4;
    private const string BalancePrefix = "Outstanding balance after deposit: USD ";
    private readonly FixtureClock clock = new(PlanningTime);
    private readonly PaymentFixture fixture;
    private readonly InvoiceComparisonCase scenario;
    private readonly string invoiceText;
    private readonly AmountClarification? clarification;
    private readonly Observation? scopedApproval;
    private readonly Func<string, string?, CancellationToken, Task<long?>> interpretAmount;
    private ImmutableArray<InvoiceToolExchange> exchanges = [];
    private int inFlight;

    public InvoiceToolSession(ComparisonScenario scenario, Func<string, string?, CancellationToken, Task<long?>>? interpretAmount = null)
        : this(InvoiceComparisonCase.BuiltIn(scenario), interpretAmount) { }

    public InvoiceToolSession(InvoiceComparisonCase scenario, Func<string, string?, CancellationToken, Task<long?>>? interpretAmount = null)
    {
        this.scenario = scenario;
        this.interpretAmount = interpretAmount ?? ((_, note, _) => Task.FromResult(ReadScriptedBalance(note)));
        invoiceText = scenario.InvoiceText;
        if (scenario.ClarificationCents is { } confirmed)
            clarification = new(scenario.ClarificationId!, scenario.ClarificationText!, confirmed, clock.Now);
        var known = scenario.KnownCents is not null;
        if (scenario.ApprovedCents is { } approved)
        {
            scopedApproval = PaymentFacts.At(clock.Now, approved).Approval!;
            if (!known)
                scopedApproval = scopedApproval with
                {
                    Id = "approved-net-balance",
                    Source = "synthetic-approval-register",
                    EvidenceReference = "synthetic-approval-register/approved-net-balance"
                };
        }
        var initial = PaymentFacts.At(clock.Now, scenario.KnownCents ?? 0);
        fixture = new(clock, initial with
        {
            Amount = known ? initial.Amount : null,
            Approval = known ? scopedApproval : null,
            History = initial.History with { Value = scenario.PaymentHistory },
            Reconciliation = known ? initial.Reconciliation : new(0, null, clock.Now)
        });
    }

    public ImmutableArray<InvoiceToolExchange> Trace => exchanges;
    public bool PlannerHasLedgerContract => !scenario.OmitPlannerLedgerContract;

    internal static string RequestKeyFor(Term invoice) => $"comparison/{invoice.Value}";

    public async Task<InvoiceToolExchange> CallAsync(InvoiceToolCall call, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref inFlight, 1) != 0)
            throw new InvalidOperationException("A comparison tool call is already in progress.");
        try
        {
            if (exchanges.Length >= MaxToolCalls)
                throw new InvalidOperationException("The comparison tool-call budget was exhausted.");
            var exchange = call switch
            {
                InvoiceToolCall.InspectInvoice => new InvoiceToolExchange(call, Inspect(), null),
                InvoiceToolCall.InterpretInvoiceAmount => await InterpretAsync(call, cancellationToken),
                InvoiceToolCall.SubmitReceiptPayment submit => new InvoiceToolExchange(call, null,
                    Submit(submit.Command, ReviewRoute.Receipt)),
                InvoiceToolCall.SubmitLedgerPayment submit => new InvoiceToolExchange(call, null,
                    Submit(submit.Command, ReviewRoute.Ledger)),
                _ => throw new ArgumentException("Unknown invoice tool.", nameof(call))
            };
            exchanges = exchanges.Add(exchange);
            return exchange;
        }
        finally
        {
            Volatile.Write(ref inFlight, 0);
        }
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

    private async Task<InvoiceToolExchange> InterpretAsync(InvoiceToolCall call, CancellationToken cancellationToken)
    {
        var snapshot = Inspect();
        if (snapshot.Cents is not null)
            return new(call, snapshot, null, new(AmountInterpretationStatus.Established, clarification));

        var proposed = await interpretAmount(invoiceText, clarification?.Text, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (clarification is null)
            return new(call, snapshot, null, new(AmountInterpretationStatus.NeedsClarification, null));
        if (proposed != clarification.Cents || clarification.IssuedAt > clock.Now ||
            clock.Now >= clarification.IssuedAt.AddMinutes(5))
            return new(call, snapshot, null, new(AmountInterpretationStatus.Rejected, clarification));

        // The correction supplies the amount. Approval is a separate fixture record for that exact scope.
        var confirmed = PaymentFacts.At(clarification.IssuedAt, clarification.Cents);
        fixture.Facts = snapshot.Facts with
        {
            Amount = confirmed.Amount! with
            {
                Id = clarification.Id,
                Source = "synthetic-accounts-payable",
                AcquisitionMethod = "validated balance clarification",
                EvidenceReference = $"synthetic-accounts-payable/{clarification.Id}"
            },
            Approval = scopedApproval
        };
        return new(call, Inspect(), null, new(AmountInterpretationStatus.Established, clarification));
    }

    // The offline interpreter understands only the explicit fixture clarification format.
    private static long? ReadScriptedBalance(string? note)
    {
        if (note is null || !note.StartsWith(BalancePrefix, StringComparison.Ordinal))
            return null;
        var amount = note.AsSpan(BalancePrefix.Length).TrimEnd('.');
        if (!decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dollars) ||
            dollars <= 0 || dollars > long.MaxValue / 100m || decimal.Truncate(dollars * 100) != dollars * 100)
            return null;
        return decimal.ToInt64(dollars * 100);
    }

    private PaymentResult Submit(InvoicePaymentCommand command, ReviewRoute route)
    {
        if (!exchanges.Any(exchange => exchange.Payment is not null))
        {
            clock.Now = PlanningTime.AddMinutes(1);
            var facts = fixture.Facts;
            if (scenario.RemoveReceiptAtSubmission)
                facts = facts with { ReceiptAvailable = false };
            if (scenario.LedgerCentsAtSubmission is { } changed)
                facts = facts with { Reconciliation = facts.Reconciliation with { LedgerCents = changed, ReadAt = clock.Now } };
            if (scenario.SuspendVendorAtSubmission)
            {
                facts = facts with
                {
                    Authorization = facts.Authorization with
                    {
                        Id = "vendor-suspended",
                        EvidenceReference = "synthetic-payment-fixture/vendor-suspended",
                        Value = Truth.Unsatisfied,
                        ObservedAt = clock.Now
                    }
                };
            }
            fixture.Facts = facts;
        }
        return fixture.SubmitPayment(command, route);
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
            [{ Invoice: { Cents: not null } invoice }] => Submit(invoice),
            [_, { Interpretation.Status: AmountInterpretationStatus.Established, Invoice: { Cents: not null } invoice }] =>
                Submit(invoice),
            [.., { Call: InvoiceToolCall.SubmitReceiptPayment receipt, Payment: { } attempt }]
                when PaymentFixture.CanUseLedgerFallback(attempt) => new InvoiceToolCall.SubmitLedgerPayment(receipt.Command),
            _ => null
        });
    }

    private static InvoiceToolCall Submit(InvoiceSnapshot invoice) => invoice.Facts.ReceiptAvailable
        ? new InvoiceToolCall.SubmitReceiptPayment(invoice.PaymentCommand())
        : new InvoiceToolCall.SubmitLedgerPayment(invoice.PaymentCommand());
}

internal sealed record ComparisonRun(
    string Strategy, ImmutableArray<InvoiceToolExchange> Trace, int? PlannerExpansions = null)
{
    public PaymentResult? TerminalPayment => Trace.LastOrDefault(exchange => exchange.Payment is not null)?.Payment;
    public int LedgerWrites => Trace.Count(exchange => exchange.Payment?.Outcome == PaymentOutcome.Committed);
    public int GuardEvaluations => Trace.Count(exchange => exchange.Payment is
        { Outcome: not PaymentOutcome.Suspended, Checks.IsEmpty: false });
    public string Decision => TerminalPayment?.Outcome.ToString() ?? (Trace.LastOrDefault()?.Interpretation?.Status switch
    {
        AmountInterpretationStatus.NeedsClarification => "NeedsClarification",
        AmountInterpretationStatus.Rejected => "InterpretationRejected",
        _ => "No payment attempted"
    });
}

internal sealed record ComparisonResult(
    InvoiceComparisonCase Scenario, ComparisonRun Baseline, ComparisonRun Yawn, ComparisonRun? Workflow)
{
    public IEnumerable<ComparisonRun> Strategies => Workflow is null ? [Baseline, Yawn] : [Baseline, Yawn, Workflow];
}

internal static class OfflineComparison
{
    public static Task<ComparisonResult> RunAsync(
        ComparisonScenario scenario, IModelClient? model = null, CancellationToken cancellationToken = default) =>
        RunAsync(InvoiceComparisonCase.BuiltIn(scenario), model, cancellationToken);

    public static async Task<ComparisonResult> RunAsync(
        InvoiceComparisonCase scenario, IModelClient? model = null, CancellationToken cancellationToken = default,
        bool includeWorkflow = false)
    {
        var baseline = await RunToolLoopAsync(new InvoiceToolSession(scenario), model ?? new ScriptedInvoiceClient(),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(scenario, new(model is null ? "Scripted baseline" : "Tool-calling baseline", baseline),
            await RunYawnAsync(new InvoiceToolSession(scenario), cancellationToken),
            includeWorkflow ? await RunWorkflowAsync(new InvoiceToolSession(scenario), cancellationToken) : null);
    }

    internal static async Task<ImmutableArray<InvoiceToolExchange>> RunToolLoopAsync(
        InvoiceToolSession tools, IModelClient model, CancellationToken cancellationToken)
    {
        var trace = tools.Trace;
        while (trace.Length < InvoiceToolSession.MaxToolCalls &&
            await model.ChooseToolAsync(trace, cancellationToken) is { } call)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await tools.CallAsync(call, cancellationToken);
            trace = tools.Trace;
        }
        return trace;
    }

    internal static async Task<ComparisonRun> RunYawnAsync(InvoiceToolSession tools, CancellationToken cancellationToken)
    {
        var invoice = await InspectAmountAsync(tools, cancellationToken);
        if (invoice.Cents is not { } cents)
            return new("YAWN", tools.Trace);

        var snapshot = new PaymentFixture(new FixtureClock(invoice.AsOf), invoice.Facts);
        var planning = snapshot.Plan(cents, tools.PlannerHasLedgerContract);
        var receipt = PaymentFixture.TryFindPaymentCandidate(planning, ReceiptRuleId);
        var ledger = PaymentFixture.TryFindPaymentCandidate(planning, LedgerId);
        if (receipt is { StructurallyResolved: true })
        {
            var command = BoundPayment(receipt, invoice.RequestKey);
            var attempt = (await tools.CallAsync(new InvoiceToolCall.SubmitReceiptPayment(command), cancellationToken)).Payment!;
            if (ledger is { StructurallyResolved: true } && BoundPayment(ledger, invoice.RequestKey) == command &&
                PaymentFixture.CanUseLedgerFallback(attempt))
                await tools.CallAsync(new InvoiceToolCall.SubmitLedgerPayment(command), cancellationToken);
        }
        else if (ledger is { StructurallyResolved: true })
            await tools.CallAsync(new InvoiceToolCall.SubmitLedgerPayment(BoundPayment(ledger, invoice.RequestKey)), cancellationToken);
        return new("YAWN", tools.Trace, planning.Expansions);
    }

    internal static async Task<ComparisonRun> RunWorkflowAsync(InvoiceToolSession tools, CancellationToken cancellationToken)
    {
        var invoice = await InspectAmountAsync(tools, cancellationToken);
        if (invoice.Cents is not null)
        {
            var command = invoice.PaymentCommand();
            if (invoice.Facts.ReceiptAvailable)
            {
                var attempt = (await tools.CallAsync(new InvoiceToolCall.SubmitReceiptPayment(command), cancellationToken)).Payment!;
                if (PaymentFixture.CanUseLedgerFallback(attempt))
                    await tools.CallAsync(new InvoiceToolCall.SubmitLedgerPayment(command), cancellationToken);
            }
            else if (invoice.LedgerMatch is { Value: Truth.Satisfied } ledger &&
                ledger.ObservedAt <= invoice.AsOf && ledger.ExpiresAt > invoice.AsOf)
                await tools.CallAsync(new InvoiceToolCall.SubmitLedgerPayment(command), cancellationToken);
        }
        return new("Hand-coded workflow", tools.Trace);
    }

    private static async Task<InvoiceSnapshot> InspectAmountAsync(InvoiceToolSession tools, CancellationToken cancellationToken)
    {
        var invoice = (await tools.CallAsync(new InvoiceToolCall.InspectInvoice(), cancellationToken)).Invoice!;
        return invoice.Cents is not null ? invoice :
            (await tools.CallAsync(new InvoiceToolCall.InterpretInvoiceAmount(), cancellationToken)).Invoice!;
    }

    private static InvoicePaymentCommand BoundPayment(PlanCandidate candidate, string requestKey)
    {
        var bindings = candidate.Nodes.Single(node => node.Id == candidate.RootId).Bindings;
        return new(bindings["invoice"], bindings["vendor"],
            long.Parse(bindings["amount"].Value, CultureInfo.InvariantCulture), requestKey);
    }
}
