using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed class ComparisonTraceWriter(TextWriter output)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public void Start(string mode, string fixtureSet, string? model = null, OpenAiBudget? budget = null, int? runDeadlineSeconds = null)
    {
        var version = typeof(ComparisonTraceWriter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        Write(new
        {
            kind = "comparison",
            schemaVersion = 1,
            recordedAt = DateTimeOffset.UtcNow,
            assemblyVersion = version,
            buildRevision = version?.Split('+', 2).Skip(1).FirstOrDefault(),
            mode, fixtureSet, model, budget, runDeadlineSeconds,
            toolCallLimit = InvoiceToolSession.MaxToolCalls,
            fixtureClockStart = InvoiceFixture.PlanningTime,
            policy = new
            {
                payment = $"{InvoiceFixture.PaymentContract.Id}@{InvoiceFixture.PaymentContract.Version}",
                receipt = $"{InvoiceFixture.ReceiptRule.Id}@{InvoiceFixture.ReceiptRule.Version}"
            },
            fingerprints = new
            {
                toolSchema = Digest(InvoiceToolWire.Tools.GetRawText()),
                selectionInstructions = Digest(OpenAiInvoiceClient.Instructions),
                interpretationInstructions = Digest(OpenAiAmountInterpreter.Instructions),
                interpretationSchema = Digest(JsonSerializer.Serialize(OpenAiAmountInterpreter.Format))
            }
        });
    }

    public void WriteCase(InvoiceComparisonCase fixture) =>
        Write(new { kind = "case", caseId = fixture.Id, fixtureHash = Digest(JsonSerializer.Serialize(fixture, Json)), fixture });

    public void WriteRun(string caseId, ComparisonRun run, ExpectedPayment? expected = null,
        ImmutableArray<ModelGeneration> generations = default, int inputCounts = 0, OpenAiUsage? usage = null, string? error = null)
    {
        foreach (var (entry, index) in run.Trace.Select((entry, index) => (entry, index)))
        {
            string tool;
            object? arguments = null;
            switch (entry.Call)
            {
                case InvoiceToolCall.InspectInvoice:
                    tool = "inspect-invoice";
                    break;
                case InvoiceToolCall.InterpretInvoiceAmount:
                    tool = "interpret-invoice-amount";
                    break;
                case InvoiceToolCall.SubmitReceiptPayment submit:
                    tool = "submit-receipt-payment";
                    arguments = new { invoice = submit.Command.Invoice.Value, vendor = submit.Command.Vendor.Value,
                        submit.Command.Cents, requestId = submit.Command.RequestKey };
                    break;
                default:
                    throw new InvalidOperationException("Unknown comparison tool.");
            }
            using var result = JsonDocument.Parse(InvoiceToolWire.WriteResult(entry));
            Write(new
            {
                kind = "tool", caseId, run.Strategy, sequence = index + 1, tool, arguments,
                fixtureTime = entry.Payment?.CheckedAt ?? entry.Invoice?.AsOf,
                result = result.RootElement
            });
        }
        foreach (var call in generations.IsDefault ? [] : generations)
            Write(new { kind = "model", caseId, run.Strategy, call });

        var committed = run.Trace.FirstOrDefault(exchange => exchange.Payment?.Outcome == PaymentOutcome.Committed)?.Payment?.Entry;
        Write(new
        {
            kind = "result", caseId, run.Strategy, run.Decision,
            goal = run.TerminalPayment?.GoalEvidence.Value ?? Truth.Unknown,
            toolCalls = run.Trace.Length, run.LedgerWrites, paidCents = committed?.Cents, run.PlannerExpansions,
            modelCalls = generations.IsDefault ? 0 : generations.Length, inputCounts, usage, expected,
            matchesExpected = expected?.Matches(run), error
        });
    }

    private void Write<T>(T row)
    {
        output.WriteLine(JsonSerializer.Serialize(row, Json));
        output.Flush();
    }

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
