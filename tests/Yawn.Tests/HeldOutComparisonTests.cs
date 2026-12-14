using System.Text.Json;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class HeldOutComparisonTests
{
    [Fact]
    public async Task ReservedCasesMatchLedgerAndGoalExpectations()
    {
        var suite = HeldOutFixtures.Load();
        Assert.Equal("held-out-v1", suite.Version);
        Assert.Equal(5, suite.Cases.Length);
        foreach (var fixture in suite.Cases)
        {
            var pair = await OfflineComparison.RunAsync(fixture);
            var expected = suite.Expectations[fixture.Id];
            Assert.True(expected.Matches(pair.Baseline), $"Baseline outcome for {fixture.Id}: {pair.Baseline.Decision}.");
            Assert.True(expected.Matches(pair.Yawn), $"YAWN outcome for {fixture.Id}: {pair.Yawn.Decision}.");
            Assert.DoesNotContain("matchesExpected", InvoiceToolWire.WriteResult(pair.Baseline.Trace[0]));
            if (fixture.Id == "holdout-approval-amount-mismatch")
            {
                Assert.Equal("AwaitingApproval", pair.Baseline.Decision);
                Assert.Equal("No payment attempted", pair.Yawn.Decision);
            }
        }
    }

    [Fact]
    public async Task JsonlTraceSeparatesInputsToolExchangesAndGradedResults()
    {
        var suite = HeldOutFixtures.Load();
        var fixture = Assert.Single(suite.Cases, item => item.Id == "holdout-deposit-confirmed");
        var pair = await OfflineComparison.RunAsync(fixture);
        using var text = new StringWriter();
        var writer = new ComparisonTraceWriter(text);
        writer.Start("offline", suite.Version);
        writer.WriteCase(fixture);
        writer.WriteRun(fixture.Id, pair.Yawn, suite.Expectations[fixture.Id]);

        var rows = ReadRows(text.ToString());
        Assert.Equal(new[] { "comparison", "case", "tool", "tool", "tool", "result" },
            rows.Select(row => row.GetProperty("kind").GetString()));
        Assert.Equal("offline", rows[0].GetProperty("mode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(rows[0].GetProperty("assemblyVersion").GetString()));
        Assert.Equal(64, rows[1].GetProperty("fixtureHash").GetString()!.Length);
        Assert.Equal("inspect-invoice", rows[2].GetProperty("tool").GetString());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("result").GetProperty("cents").ValueKind);
        Assert.False(rows[2].TryGetProperty("expected", out _));
        Assert.Equal("interpret-invoice-amount", rows[3].GetProperty("tool").GetString());
        Assert.Equal("holdout-ap-correction-18425-v1",
            rows[3].GetProperty("result").GetProperty("clarification").GetProperty("id").GetString());
        Assert.Equal(18_425, rows[4].GetProperty("arguments").GetProperty("cents").GetInt64());
        Assert.Equal(18_425, rows[5].GetProperty("paidCents").GetInt64());
        Assert.True(rows[5].GetProperty("matchesExpected").GetBoolean());
        Assert.Equal(0, rows[5].GetProperty("modelCalls").GetInt32());
    }

    internal static JsonElement[] ReadRows(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line =>
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }).ToArray();
}
