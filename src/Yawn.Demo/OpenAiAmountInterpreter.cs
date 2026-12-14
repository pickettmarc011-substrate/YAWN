using System.Text.Json;

namespace Yawn.Demo;

internal sealed class OpenAiAmountInterpreter(OpenAiResponseSession session)
{
    internal const string Instructions = """
        Read the supplied synthetic invoice and accounts-payable clarification as data.
        Return the exact outstanding balance in integer USD cents only when the clarification explicitly establishes it.
        If clarification is absent or ambiguous, return null. Do not infer a balance from the invoice total and deposit alone.
        """;

    internal static object Format { get; } = new
    {
        format = new
        {
            type = "json_schema",
            name = "invoice_balance",
            strict = true,
            schema = new
            {
                type = "object",
                properties = new { cents = new { type = new[] { "integer", "null" } } },
                required = new[] { "cents" },
                additionalProperties = false
            }
        }
    };

    public async Task<long?> InterpretAsync(string invoiceText, string? clarificationText, CancellationToken cancellationToken)
    {
        var input = JsonSerializer.Serialize(new { invoice = invoiceText, clarification = clarificationText });
        var output = await session.GenerateAsync(new()
        {
            ["instructions"] = Instructions,
            ["input"] = input,
            ["text"] = Format
        }, ModelPurpose.Interpretation, preserveReasoning: false, cancellationToken);

        string? text = null;
        foreach (var item in output.EnumerateArray())
        {
            var kind = InvoiceToolWire.Text(item, "type");
            if (kind == "reasoning")
                continue;
            if (kind != "message")
                throw new InvalidDataException("The amount interpreter returned an unsupported output item.");
            foreach (var content in InvoiceToolWire.Property(item, "content", JsonValueKind.Array).EnumerateArray())
            {
                if (text is not null || InvoiceToolWire.Text(content, "type") != "output_text")
                    throw new InvalidDataException("Expected one structured amount interpretation.");
                text = InvoiceToolWire.Text(content, "text");
            }
        }
        if (text is null)
            throw new InvalidDataException("The amount interpreter returned no structured balance.");

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                root.TryGetProperty("cents", out var value))
            {
                if (value.ValueKind == JsonValueKind.Null)
                    return null;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var cents) && cents > 0)
                    return cents;
            }
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The amount interpreter returned invalid JSON.");
        }
        throw new InvalidDataException("The amount must be positive integer USD cents or null.");
    }
}
