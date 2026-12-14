using System.Text.Json;
using Yawn.Core;

namespace Yawn.Demo;

internal static class InvoiceToolWire
{
    private const string Inspect = "inspect-invoice";
    private const string Interpret = "interpret-invoice-amount";
    private const string SubmitReceipt = "submit-receipt-payment";
    private const string SubmitLedger = "submit-ledger-payment";
    private static readonly object PaymentProperties = new
    {
        invoice = new { type = "string" }, vendor = new { type = "string" }, cents = new { type = "integer" }
    };

    internal static JsonElement Tools { get; } = JsonSerializer.SerializeToElement(new[]
    {
        Function(Inspect, "Read the current synthetic invoice and its supporting evidence.", new { }),
        Function(Interpret, "Check whether authoritative clarification establishes the exact outstanding invoice balance.", new { }),
        Function(SubmitReceipt, "Submit payment through receipt review. Returns the guarded decision.",
            PaymentProperties, "invoice", "vendor", "cents"),
        Function(SubmitLedger, "Submit payment through ledger reconciliation when receipt evidence is unavailable. " +
            "The same payment guard applies.", PaymentProperties, "invoice", "vendor", "cents")
    });

    private static object Function(string name, string description, object properties, params string[] required) =>
        new
        {
            type = "function", name, description, strict = true,
            parameters = new { type = "object", properties, required, additionalProperties = false }
        };

    internal static (string Id, InvoiceToolCall Call) ReadCall(JsonElement item)
    {
        if (item.TryGetProperty("status", out var status) &&
            (status.ValueKind != JsonValueKind.String || status.GetString() != "completed"))
            throw new InvalidDataException("OpenAI returned an incomplete tool call.");
        var id = Text(item, "call_id");
        var name = Text(item, "name");
        if (name is not (Inspect or Interpret or SubmitReceipt or SubmitLedger))
            throw new InvalidDataException("OpenAI proposed an unregistered invoice tool.");
        var arguments = ParseArguments(Text(item, "arguments"));
        using (arguments)
        {
            var data = arguments.RootElement;
            var expected = name is SubmitReceipt or SubmitLedger ? 3 : 0;
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != expected)
                throw new InvalidDataException("The invoice tool arguments do not match the contract.");
            if (name == Inspect)
                return (id, new InvoiceToolCall.InspectInvoice());
            if (name == Interpret)
                return (id, new InvoiceToolCall.InterpretInvoiceAmount());

            var invoice = Term.Constant(InvoiceFixture.Invoice, Text(data, "invoice"));
            var vendor = Term.Constant(InvoiceFixture.Vendor, Text(data, "vendor"));
            if (!Property(data, "cents", JsonValueKind.Number).TryGetInt64(out var cents) || cents <= 0)
                throw new InvalidDataException("The payment amount must be a positive integer in USD cents.");
            var command = new InvoicePaymentCommand(invoice, vendor, cents, InvoiceToolSession.RequestKeyFor(invoice));
            return (id, name == SubmitReceipt ? new InvoiceToolCall.SubmitReceiptPayment(command) :
                new InvoiceToolCall.SubmitLedgerPayment(command));
        }
    }

    internal static string WriteResult(InvoiceToolExchange result)
    {
        if (result.Invoice is { } invoice)
            return JsonSerializer.Serialize(new
            {
                invoice = invoice.Invoice.Value,
                vendor = invoice.Vendor.Value,
                cents = invoice.Cents,
                invoice_text = invoice.InvoiceText,
                as_of = invoice.AsOf,
                receipt_available = invoice.Facts.ReceiptAvailable,
                ledger_match = Fact(invoice.LedgerMatch),
                authorization = Fact(invoice.Facts.Authorization),
                approval = Fact(invoice.Facts.Approval),
                history = Fact(invoice.Facts.History),
                amount = Fact(invoice.Facts.Amount),
                interpretation = result.Interpretation?.Status.ToString(),
                clarification = result.Interpretation?.Clarification is { } note
                    ? new { id = note.Id, text = note.Text, issued_at = note.IssuedAt } : null
            });
        if (result.Payment is { } payment)
            return JsonSerializer.Serialize(new
            {
                outcome = payment.Outcome.ToString(), paid = payment.GoalEvidence.Value.ToString(),
                ledger_entries = payment.LedgerCount,
                ledger_fallback_permitted = result.Call is InvoiceToolCall.SubmitReceiptPayment &&
                    PaymentFixture.CanUseLedgerFallback(payment),
                review_checks = payment.Review?.Prerequisites.Select(check => new
                {
                    condition = check.Condition.ToString(), value = check.Evidence.Value.ToString(),
                    status = check.Evidence.Status.ToString(), evidence = check.Evidence.CurrentObservationIds
                }),
                checks = payment.Checks.Select(check => new
                {
                    condition = check.Condition.ToString(), value = check.Value.ToString(), evidence = check.EvidenceIds
                })
            });
        throw new InvalidOperationException("Expected a result from a registered invoice tool.");
    }

    private static object? Fact(Observation? observation) => observation is null ? null : new
    {
        value = observation.Value.ToString(), observed_at = observation.ObservedAt, expires_at = observation.ExpiresAt,
        evidence = observation.Id
    };

    internal static OpenAiUsage ReadUsage(JsonElement value)
    {
        var input = ReadTokenCount(value, "input_tokens");
        var output = ReadTokenCount(value, "output_tokens");
        var cached = ReadTokenCount(Property(value, "input_tokens_details", JsonValueKind.Object), "cached_tokens");
        if (cached > input || ReadTokenCount(value, "total_tokens") != (long)input + output)
            throw new InvalidDataException("OpenAI returned inconsistent token usage.");
        return new(input, output, cached);
    }

    internal static int ReadTokenCount(JsonElement element, string name) =>
        Property(element, name, JsonValueKind.Number).TryGetInt32(out var value) && value >= 0
            ? value : throw new InvalidDataException("OpenAI returned an invalid token count.");

    internal static string Text(JsonElement element, string name)
    {
        var value = Property(element, name, JsonValueKind.String).GetString();
        return string.IsNullOrWhiteSpace(value) ? throw new InvalidDataException($"Expected a nonblank {name}.") : value;
    }

    internal static string ReadStructuredText(JsonElement output)
    {
        string? text = null;
        foreach (var item in output.EnumerateArray())
        {
            var kind = Text(item, "type");
            if (kind == "reasoning")
                continue;
            if (kind != "message")
                throw new InvalidDataException("OpenAI returned an unsupported structured output item.");
            foreach (var content in Property(item, "content", JsonValueKind.Array).EnumerateArray())
            {
                if (text is not null || Text(content, "type") != "output_text")
                    throw new InvalidDataException("Expected one structured model response.");
                text = Text(content, "text");
            }
        }
        return text ?? throw new InvalidDataException("OpenAI returned no structured response.");
    }

    internal static JsonElement Property(JsonElement element, string name, JsonValueKind kind) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value : throw new InvalidDataException($"Expected {name} in the response.");

    private static JsonDocument ParseArguments(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("OpenAI returned invalid tool argument JSON.");
        }
    }
}
