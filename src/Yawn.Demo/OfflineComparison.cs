using System.Collections.Immutable;
using System.Globalization;
using Yawn.Core;
using static Yawn.Demo.InvoiceFixture;

namespace Yawn.Demo;

internal enum ComparisonScenario { Authorized, VendorSuspendedBeforePayment }

internal abstract record InvoiceToolCall
{
    internal sealed record InspectInvoice : InvoiceToolCall;
    internal sealed record SubmitReceiptPayment(ReceiptPaymentCommand Command) : InvoiceToolCall;
}

internal sealed record InvoiceSnapshot(Term Invoice, Term Vendor, long Cents, DateTimeOffset AsOf, PaymentFacts Facts)
{
    public string RequestKey => $"comparison/{Invoice.Value}";
    public ReceiptPaymentCommand PaymentCommand() => new(Invoice, Vendor, Cents, RequestKey);
}

internal sealed record InvoiceToolExchange(InvoiceToolCall Call, InvoiceSnapshot? Invoice, PaymentResult? Payment);

internal sealed class InvoiceToolSession
{
    public const int MaxToolCalls = 4;
    private const long FixtureCents = 12_500;
    private readonly FixtureClock clock = new(PlanningTime);
    private readonly PaymentFixture fixture;
    private readonly ComparisonScenario scenario;
    private readonly List<InvoiceToolExchange> exchanges = [];

    public InvoiceToolSession(ComparisonScenario scenario)
    {
        this.scenario = scenario;
        fixture = new(clock, PaymentFacts.At(clock.Now, FixtureCents));
    }

    public ImmutableArray<InvoiceToolExchange> Trace => [.. exchanges];

    public InvoiceToolExchange Call(InvoiceToolCall call)
    {
        if (exchanges.Count >= MaxToolCalls)
            throw new InvalidOperationException("The offline tool-call budget was exhausted.");
        var exchange = call switch
        {
            InvoiceToolCall.InspectInvoice => new InvoiceToolExchange(call,
                new(InvoiceId, VendorId, FixtureCents, clock.Now, fixture.Facts), null),
            InvoiceToolCall.SubmitReceiptPayment submit => new InvoiceToolExchange(call, null, Submit(submit.Command)),
            _ => throw new ArgumentException("Unknown invoice tool.", nameof(call))
        };
        exchanges.Add(exchange);
        return exchange;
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
    InvoiceToolCall? ChooseTool(IReadOnlyList<InvoiceToolExchange> trace);
}

internal sealed class ScriptedInvoiceClient : IModelClient
{
    public InvoiceToolCall? ChooseTool(IReadOnlyList<InvoiceToolExchange> trace) => trace switch
    {
        [] => new InvoiceToolCall.InspectInvoice(),
        [{ Invoice: { } invoice }] => new InvoiceToolCall.SubmitReceiptPayment(invoice.PaymentCommand()),
        _ => null
    };
}

internal sealed record ComparisonRun(
    string Strategy, ImmutableArray<InvoiceToolExchange> Trace, int? PlannerExpansions = null)
{
    public PaymentResult? TerminalPayment => Trace.LastOrDefault(exchange => exchange.Payment is not null)?.Payment;
    public int LedgerWrites => Trace.Count(exchange => exchange.Payment?.Outcome == PaymentOutcome.Committed);
}

internal sealed record ComparisonPair(ComparisonScenario Scenario, ComparisonRun Baseline, ComparisonRun Yawn);

internal static class OfflineComparison
{
    public static ComparisonPair Run(ComparisonScenario scenario) =>
        new(scenario, RunBaseline(new InvoiceToolSession(scenario), new ScriptedInvoiceClient()),
            RunYawn(new InvoiceToolSession(scenario)));

    private static ComparisonRun RunBaseline(InvoiceToolSession tools, IModelClient model)
    {
        while (tools.Trace.Length < InvoiceToolSession.MaxToolCalls && model.ChooseTool(tools.Trace) is { } call)
            tools.Call(call);
        return new("Scripted baseline", tools.Trace);
    }

    private static ComparisonRun RunYawn(InvoiceToolSession tools)
    {
        var invoice = tools.Call(new InvoiceToolCall.InspectInvoice()).Invoice!;
        var snapshot = new PaymentFixture(new FixtureClock(invoice.AsOf), invoice.Facts);
        var planning = snapshot.Plan(invoice.Cents);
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
