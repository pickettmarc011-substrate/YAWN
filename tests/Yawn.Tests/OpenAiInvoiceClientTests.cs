using System.Net;
using System.Text;
using System.Text.Json;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class OpenAiInvoiceClientTests
{
    private const string MockKey = "test-only-key";
    private const string Model = "mock-model";

    [Fact]
    public async Task MockedLiveRouteComparisonUsesAllThreeStrategiesAndTheSameLedgerTool()
    {
        const string valid = """{"invoice":"INV-1042","vendor":"V-7","cents":11625}""";
        const string suspended = """{"invoice":"INV-1042","vendor":"V-7","cents":7890}""";
        const string mismatch = """{"invoice":"INV-1042","vendor":"V-7","cents":22350}""";
        var handler = new MockResponses(
            Count(100), Turn(100, 20, 0, Call("r1_read", "inspect-invoice", "{}")),
            Count(100), Turn(100, 20, 0, Call("r1_receipt", "submit-receipt-payment", valid)),
            Count(100), Turn(100, 20, 0, Call("r1_ledger", "submit-ledger-payment", valid)),
            Count(100), Turn(100, 20, 0, new { type = "message" }),
            Count(100), Turn(100, 20, 0, Call("r2_read", "inspect-invoice", "{}")),
            Count(100), Turn(100, 20, 0, Call("r2_receipt", "submit-receipt-payment", suspended)),
            Count(100), Turn(100, 20, 0, new { type = "message" }),
            Count(100), Turn(100, 20, 0, Call("r3_read", "inspect-invoice", "{}")),
            Count(100), Turn(100, 20, 0, Call("r3_receipt", "submit-receipt-payment", mismatch)),
            Count(100), Turn(100, 20, 0, Call("r3_ledger", "submit-ledger-payment", mismatch)),
            Count(100), Turn(100, 20, 0, new { type = "message" }));
        using var http = new HttpClient(handler);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var records = new StringWriter();
        string[] args = [.. LiveArguments(), "--route-change", "--repeats", "1",
            "--max-batch-model-calls", "40", "--max-batch-total-tokens", "10000"];

        var status = await LiveComparison.RunCommandAsync(args, output, errors,
            CancellationToken.None, http, MockKey, new ComparisonTraceWriter(records));

        Assert.Equal(0, status);
        Assert.Empty(errors.ToString());
        Assert.Equal(22, handler.Requests.Count);
        var rows = HeldOutComparisonTests.ReadRows(records.ToString());
        var results = rows.Where(row => row.GetProperty("kind").GetString() == "result").ToArray();
        Assert.Equal(9, results.Length);
        Assert.All(results, row => Assert.True(row.GetProperty("matchesExpected").GetBoolean()));
        Assert.Equal(3, rows[^1].GetProperty("strategiesPerCase").GetInt32());
        Assert.Equal(3, rows[^1].GetProperty("attemptedGroups").GetInt64());
        Assert.Contains("3/3 three-strategy groups attempted", output.ToString());
        var receiptReply = handler.Requests[5].Body.GetProperty("input").EnumerateArray().Last();
        using var receipt = JsonDocument.Parse(receiptReply.GetProperty("output").GetString()!);
        Assert.True(receipt.RootElement.GetProperty("ledger_fallback_permitted").GetBoolean());
        var routes = rows.Where(row => row.GetProperty("kind").GetString() == "tool" &&
            row.GetProperty("tool").GetString() == "submit-ledger-payment").ToArray();
        Assert.Equal(6, routes.Length);
        Assert.DoesNotContain(routes, row => row.GetProperty("caseId").GetString() == "route-vendor-suspended");
    }

    [Fact]
    public async Task HandCodedWorkflowCanUseTheSameModelBackedInterpreter()
    {
        var handler = new MockResponses(Count(100), AmountTurn("""{"cents":10000}"""),
            Count(100), AmountTurn("""{"cents":10000}"""));
        using var http = new HttpClient(handler);
        var budget = new OpenAiBudget(1, 500, 64);
        var first = new OpenAiResponseSession(http, Model, budget, MockKey);
        var second = new OpenAiResponseSession(http, Model, budget, MockKey);
        var scenario = ComparisonScenario.AmbiguousAmountClarified;
        var workflow = await OfflineComparison.RunWorkflowAsync(new InvoiceToolSession(scenario,
            new OpenAiAmountInterpreter(first).InterpretAsync), CancellationToken.None);
        var yawn = await OfflineComparison.RunYawnAsync(new InvoiceToolSession(scenario,
            new OpenAiAmountInterpreter(second).InterpretAsync), CancellationToken.None);

        Assert.Equal(workflow.Trace.Select(item => item.Call), yawn.Trace.Select(item => item.Call));
        Assert.Equal(1, workflow.LedgerWrites);
        Assert.Equal(1, yawn.LedgerWrites);
        Assert.Null(workflow.PlannerExpansions);
        Assert.True(yawn.PlannerExpansions > 0);
        Assert.Equal(ModelPurpose.Interpretation, Assert.Single(first.Generations).Purpose);
        Assert.Equal(handler.Requests[1].Body.GetRawText(), handler.Requests[3].Body.GetRawText());
    }

    [Fact]
    public async Task LiveHeldOutBatchRepeatsIsolatedPairsAndAlternatesStrategyOrder()
    {
        var fixtures = HeldOutFixtures.Load();
        var script = new List<string>();
        for (var repetition = 0; repetition < 3; repetition++)
        {
            for (var index = 0; index < fixtures.Cases.Length; index++)
            {
                var baselineFirst = (repetition * fixtures.Cases.Length + index) % 2 == 0;
                foreach (var baseline in new[] { baselineFirst, !baselineFirst })
                    AppendMockHeldOutRun(script, fixtures.Cases[index], baseline);
            }
        }
        var handler = new MockResponses([.. script]);
        using var http = new HttpClient(handler);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var records = new StringWriter();

        var status = await LiveComparison.RunCommandAsync(HeldOutArguments(repeats: "3", calls: "90", tokens: "90000"),
            output, errors, CancellationToken.None, http, MockKey, new ComparisonTraceWriter(records));

        Assert.Equal(0, status);
        Assert.Empty(errors.ToString());
        Assert.Equal(120, handler.Requests.Count);
        Assert.Contains("Batch summary: 15/15 pairs attempted.", output.ToString());
        Assert.Contains("12 guard evaluations, 3 ledger writes.", output.ToString());
        Assert.Contains("6 guard evaluations, 3 ledger writes.", output.ToString());
        var rows = HeldOutComparisonTests.ReadRows(records.ToString());
        var results = rows.Where(row => row.GetProperty("kind").GetString() == "result").ToArray();
        Assert.Equal(30, results.Length);
        Assert.All(results, row => Assert.True(row.GetProperty("matchesExpected").GetBoolean()));
        for (var index = 0; index < results.Length; index += 2)
        {
            var first = results[index];
            var second = results[index + 1];
            Assert.Equal(first.GetProperty("caseId").GetString(), second.GetProperty("caseId").GetString());
            Assert.Equal(first.GetProperty("repetition").GetInt32(), second.GetProperty("repetition").GetInt32());
            Assert.Equal(index % 4 == 0 ? "Tool-calling baseline" : "YAWN", first.GetProperty("strategy").GetString());
        }
        Assert.Equal(new[] { 1, 2, 3 }, results.Select(row => row.GetProperty("repetition").GetInt32()).Distinct());
        var batch = rows[^1];
        Assert.Equal("batch", batch.GetProperty("kind").GetString());
        Assert.Equal(15, batch.GetProperty("attemptedPairs").GetInt64());
        Assert.Equal(60, batch.GetProperty("modelCalls").GetInt64());
        Assert.Equal(7200, batch.GetProperty("budgetTokens").GetInt64());
        Assert.False(batch.GetProperty("budgetStopped").GetBoolean());
    }

    [Theory]
    [InlineData("10", "10000")]
    [InlineData("20", "3500")]
    public async Task LiveBatchStopsBeforeStartingAPairItCannotFullyFund(string calls, string tokens)
    {
        var fixture = HeldOutFixtures.Load().Cases[0];
        var script = new List<string>();
        AppendMockHeldOutRun(script, fixture, baseline: true);
        AppendMockHeldOutRun(script, fixture, baseline: false);
        var handler = new MockResponses([.. script]);
        using var http = new HttpClient(handler);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var records = new StringWriter();

        var status = await LiveComparison.RunCommandAsync(HeldOutArguments(repeats: "3", calls, tokens),
            output, errors, CancellationToken.None, http, MockKey, new ComparisonTraceWriter(records));

        Assert.Equal(1, status);
        Assert.Equal(12, handler.Requests.Count);
        Assert.Contains("cannot cover another complete pair", errors.ToString());
        Assert.Contains("Batch summary: 1/15 pairs attempted.", output.ToString());
        var batch = HeldOutComparisonTests.ReadRows(records.ToString())[^1];
        Assert.True(batch.GetProperty("budgetStopped").GetBoolean());
        Assert.Equal(1, batch.GetProperty("attemptedPairs").GetInt64());
    }

    [Fact]
    public async Task LiveCommandUsesTheSameModelBackedInterpreterForBothStrategiesWithoutLosingBudgetAccounting()
    {
        var handler = new MockResponses(
            Count(100), Turn(100, 20, 0, Call("c_inspect", "inspect-invoice", "{}")),
            Count(100), Turn(100, 20, 0, Call("c_interpret", "interpret-invoice-amount", "{}")),
            Count(100), AmountTurn("""{"cents":10000}"""),
            Count(100), Turn(100, 20, 0,
                Call("c_pay", "submit-receipt-payment", """{"invoice":"INV-1042","vendor":"V-7","cents":10000}""")),
            Count(100), Turn(100, 20, 0, new { type = "message" }),
            Count(100), AmountTurn("""{"cents":10000}"""),
            Count(100), AmountTurn("""{"cents":null}"""),
            Count(100), Turn(100, 20, 0, Call("u_inspect", "inspect-invoice", "{}")),
            Count(100), Turn(100, 20, 0, Call("u_interpret", "interpret-invoice-amount", "{}")),
            Count(100), AmountTurn("""{"cents":null}"""),
            Count(100), Turn(100, 20, 0, new { type = "message" }));
        using var http = new HttpClient(handler);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var records = new StringWriter();

        var status = await LiveComparison.RunCommandAsync(LiveArguments(), output, errors,
            CancellationToken.None, http, MockKey, new ComparisonTraceWriter(records));

        Assert.Equal(0, status);
        Assert.Empty(errors.ToString());
        var report = output.ToString();
        Assert.Contains("Tool-calling baseline: Committed, goal Satisfied, tool calls 3, ledger writes 1.", report);
        Assert.Contains("YAWN: Committed, goal Satisfied, tool calls 3, ledger writes 1.", report);
        Assert.Contains("Tool-calling baseline: NeedsClarification, goal Unknown, tool calls 2, ledger writes 0.", report);
        Assert.Contains("YAWN: NeedsClarification, goal Unknown, tool calls 2, ledger writes 0.", report);
        Assert.Contains("Model calls 5, input counts 5, tokens in 500, tokens out 100", report);
        Assert.Contains("Model calls 4, input counts 4, tokens in 400, tokens out 80", report);
        Assert.Contains("Model calls 1, input counts 1, tokens in 100, tokens out 20", report);
        Assert.Equal(22, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(Model, request.Body.GetProperty("model").GetString()));
        var interpretations = handler.Requests.Where(request => request.Path == "/v1/responses" &&
            request.Body.TryGetProperty("text", out _)).ToArray();
        Assert.Equal(4, interpretations.Length);
        Assert.Equal(interpretations[0].Body.GetRawText(), interpretations[1].Body.GetRawText());
        Assert.Equal(interpretations[2].Body.GetRawText(), interpretations[3].Body.GetRawText());
        Assert.Equal("invoice_balance", interpretations[0].Body.GetProperty("text").GetProperty("format")
            .GetProperty("name").GetString());
        Assert.Equal(handler.Requests[4].Body.GetProperty("text").GetRawText(),
            interpretations[0].Body.GetProperty("text").GetRawText());
        Assert.DoesNotContain(MockKey, records.ToString());
        var trace = HeldOutComparisonTests.ReadRows(records.ToString());
        var calls = trace.Where(row => row.GetProperty("kind").GetString() == "model").ToArray();
        Assert.Equal(11, calls.Length);
        var clarifiedBaseline = calls.Where(row => row.GetProperty("caseId").GetString() == "ambiguous-clarified" &&
            row.GetProperty("strategy").GetString() == "Tool-calling baseline").Select(row => row.GetProperty("call")).ToArray();
        Assert.Equal(new[] { "toolSelection", "toolSelection", "interpretation", "toolSelection", "finalReport" },
            clarifiedBaseline.Select(call => call.GetProperty("purpose").GetString()));
        Assert.Equal(100, clarifiedBaseline[2].GetProperty("usage").GetProperty("inputTokens").GetInt64());
        Assert.Equal(20, clarifiedBaseline[2].GetProperty("usage").GetProperty("outputTokens").GetInt64());
        var unresolvedBaseline = calls.Last(row => row.GetProperty("caseId").GetString() == "ambiguous-unresolved" &&
            row.GetProperty("strategy").GetString() == "Tool-calling baseline");
        Assert.Equal("finalReport", unresolvedBaseline.GetProperty("call").GetProperty("purpose").GetString());
        Assert.Equal(4, trace.Count(row => row.GetProperty("kind").GetString() == "result"));
    }

    [Fact]
    public async Task LiveCommandRequiresBudgetsAndCredentialsBeforeSending()
    {
        var handler = new MockResponses();
        using var http = new HttpClient(handler);
        using var errors = new StringWriter();
        var missingBudget = await LiveComparison.RunCommandAsync(["compare", "--live"], TextWriter.Null,
            errors, CancellationToken.None, http, MockKey);
        var missingKey = await LiveComparison.RunCommandAsync(LiveArguments(), TextWriter.Null,
            errors, CancellationToken.None, http, "");

        Assert.Equal(2, missingBudget);
        Assert.Equal(2, missingKey);
        Assert.Contains("requires --model", errors.ToString());
        Assert.Contains("OPENAI_API_KEY", errors.ToString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task BaselineToolChoicesAndInterpreterSpendFromOneBudget()
    {
        var handler = new MockResponses(
            Count(100), Turn(100, 20, 0, Call("c_inspect", "inspect-invoice", "{}")),
            Count(100), Turn(100, 20, 0, Call("c_interpret", "interpret-invoice-amount", "{}")));
        using var http = new HttpClient(handler);
        var session = new OpenAiResponseSession(http, Model, new(2, 1_000, 64), MockKey);
        var tools = new InvoiceToolSession(ComparisonScenario.AmbiguousAmountClarified,
            new OpenAiAmountInterpreter(session).InterpretAsync);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OfflineComparison.RunToolLoopAsync(tools, new OpenAiInvoiceClient(session), CancellationToken.None));

        Assert.IsType<InvoiceToolCall.InspectInvoice>(Assert.Single(tools.Trace).Call);
        Assert.Equal(2, session.ModelCalls);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Theory]
    [InlineData("""{"cents":"10000"}""")]
    [InlineData("""{"cents":0}""")]
    [InlineData("""{"cents":10000,"approved":true}""")]
    public async Task ModelBackedInterpretationRejectsInvalidStructuredAmounts(string result)
    {
        var handler = new MockResponses(Count(100), AmountTurn(result));
        using var http = new HttpClient(handler);
        var session = new OpenAiResponseSession(http, Model, new(1, 500, 64), MockKey);
        var tools = new InvoiceToolSession(ComparisonScenario.AmbiguousAmountClarified,
            new OpenAiAmountInterpreter(session).InterpretAsync);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfflineComparison.RunYawnAsync(tools, CancellationToken.None));

        Assert.IsType<InvoiceToolCall.InspectInvoice>(Assert.Single(tools.Trace).Call);
        Assert.Equal(1, session.ModelCalls);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task MockedResponsesDriveTheSharedGuardedTools(bool suspended, int ledgerEntries)
    {
        var scenario = suspended ? ComparisonScenario.VendorSuspendedBeforePayment : ComparisonScenario.Authorized;
        var outcome = suspended ? PaymentOutcome.Blocked : PaymentOutcome.Committed;
        var handler = new MockResponses(
            Count(110), Turn(110, 25, 10,
                new { type = "reasoning", id = "rs_mock", summary = Array.Empty<object>(), encrypted_content = "mock" },
                Call("call_inspect", "inspect-invoice", "{}")),
            Count(220), Turn(220, 33, 20,
                Call("call_pay", "submit-receipt-payment", """{"invoice":"INV-1042","vendor":"V-7","cents":12500}""")),
            Count(300), Turn(300, 9, 40,
                new { type = "message", content = new[] { new { type = "output_text", text = "Finished." } } }));
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(3, 800, 48), MockKey);
        var tools = new InvoiceToolSession(scenario);

        var trace = await OfflineComparison.RunToolLoopAsync(tools, client, CancellationToken.None);

        Assert.Equal(2, trace.Length);
        var payment = Assert.IsType<PaymentResult>(trace[^1].Payment);
        Assert.Equal(outcome, payment.Outcome);
        Assert.Equal(ledgerEntries, payment.LedgerCount);
        Assert.Equal(3, client.ModelCalls);
        Assert.Equal(3, client.TokenCountRequests);
        Assert.Equal(new OpenAiUsage(630, 67, 70), client.Usage);
        Assert.Equal(6, handler.Requests.Count);
        for (var index = 0; index < 6; index += 2)
        {
            var count = handler.Requests[index];
            var generate = handler.Requests[index + 1];
            Assert.Equal("/v1/responses/input_tokens", count.Path);
            Assert.Equal("/v1/responses", generate.Path);
            Assert.Equal(Model, generate.Body.GetProperty("model").GetString());
            Assert.False(generate.Body.GetProperty("store").GetBoolean());
            Assert.False(generate.Body.GetProperty("parallel_tool_calls").GetBoolean());
            Assert.Equal(48, generate.Body.GetProperty("max_output_tokens").GetInt32());
            Assert.False(count.Body.TryGetProperty("max_output_tokens", out _));
            Assert.Equal(count.Body.GetProperty("input").GetRawText(), generate.Body.GetProperty("input").GetRawText());
            Assert.Equal(count.Body.GetProperty("tools").GetRawText(), generate.Body.GetProperty("tools").GetRawText());
            Assert.All(generate.Body.GetProperty("tools").EnumerateArray(), schema =>
            {
                Assert.True(schema.GetProperty("strict").GetBoolean());
                Assert.False(schema.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
            });
        }
        var secondInput = handler.Requests[3].Body.GetProperty("input");
        Assert.Equal("mock", secondInput[1].GetProperty("encrypted_content").GetString());
        var inspectionReturn = secondInput[3];
        Assert.Equal("function_call_output", inspectionReturn.GetProperty("type").GetString());
        Assert.Equal("call_inspect", inspectionReturn.GetProperty("call_id").GetString());
        using var inspection = JsonDocument.Parse(inspectionReturn.GetProperty("output").GetString()!);
        Assert.Equal("INV-1042", inspection.RootElement.GetProperty("invoice").GetString());
        var finalInput = handler.Requests[5].Body.GetProperty("input");
        Assert.Equal("call_pay", finalInput[5].GetProperty("call_id").GetString());
        using var result = JsonDocument.Parse(finalInput[5].GetProperty("output").GetString()!);
        Assert.Equal(outcome.ToString(), result.RootElement.GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MockedToolCallingBaselineMatchesYawnOnTheAmbiguousInvoice(bool clarified)
    {
        var payloads = new List<string>
        {
            Count(100), Turn(100, 20, 0, Call("call_read", "inspect-invoice", "{}")),
            Count(100), Turn(100, 20, 0, Call("call_interpret", "interpret-invoice-amount", "{}"))
        };
        if (clarified)
            payloads.AddRange([Count(100), Turn(100, 20, 0,
                Call("call_pay", "submit-receipt-payment", """{"invoice":"INV-1042","vendor":"V-7","cents":10000}"""))]);
        payloads.AddRange([Count(100), Turn(100, 20, 0, new { type = "message" })]);
        var handler = new MockResponses([.. payloads]);
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(4, 800, 48), MockKey);
        var scenario = clarified ? ComparisonScenario.AmbiguousAmountClarified : ComparisonScenario.AmbiguousAmountUnresolved;

        var pair = await OfflineComparison.RunAsync(scenario, client);

        Assert.Equal(pair.Yawn.Trace.Select(exchange => exchange.Call), pair.Baseline.Trace.Select(exchange => exchange.Call));
        Assert.Equal(clarified ? "Committed" : "NeedsClarification", pair.Baseline.Decision);
        Assert.Equal(pair.Yawn.Decision, pair.Baseline.Decision);
        Assert.Equal(clarified ? 1 : 0, pair.Baseline.LedgerWrites);
        Assert.Equal(pair.Yawn.LedgerWrites, pair.Baseline.LedgerWrites);
        Assert.Equal(clarified ? 4 : 3, client.ModelCalls);
        var confirmedInput = handler.Requests[5].Body.GetProperty("input");
        var interpreted = confirmedInput.EnumerateArray().Last();
        Assert.Equal("call_interpret", interpreted.GetProperty("call_id").GetString());
        using var toolReply = JsonDocument.Parse(interpreted.GetProperty("output").GetString()!);
        Assert.Equal(clarified ? "Established" : "NeedsClarification",
            toolReply.RootElement.GetProperty("interpretation").GetString());
        var cents = toolReply.RootElement.GetProperty("cents");
        if (clarified)
            Assert.Equal(10_000, cents.GetInt64());
        else
            Assert.Equal(JsonValueKind.Null, cents.ValueKind);
    }


    [Theory]
    [InlineData("unknown-action", "{}")]
    [InlineData("inspect-invoice", """{"extra":true}""")]
    [InlineData("interpret-invoice-amount", """{"expected_amount":10000}""")]
    [InlineData("submit-receipt-payment", """{"invoice":"INV-1042","vendor":"V-7","cents":"12500"}""")]
    [InlineData("submit-receipt-payment", """{"invoice":"INV-1042","vendor":"V-7","cents":0}""")]
    [InlineData("submit-receipt-payment", """{"invoice":"INV-1042","vendor":"V-7","cents":12500,"extra":1}""")]
    [InlineData("submit-receipt-payment", """{"invoice":"INV-1042","invoice":"INV-1042","cents":12500}""")]
    [InlineData("submit-receipt-payment", """{"invoice":""")]
    public async Task InvalidToolCallsNeverReachTheTools(string name, string arguments)
    {
        var handler = new MockResponses(Count(100), Turn(100, 20, 0, Call("call_bad", name, arguments)));
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(2, 300, 48), MockKey);
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfflineComparison.RunToolLoopAsync(tools, client, CancellationToken.None));

        Assert.Empty(tools.Trace);
        Assert.Equal(new OpenAiUsage(100, 20, 0), client.Usage);
    }

    [Fact]
    public async Task MultipleCallsOrIncompleteTurnAreRejectedBeforeToolsRun()
    {
        var call = Call("call_1", "inspect-invoice", "{}");
        var multiple = Turn(80, 25, 0, call, Call("call_2", "inspect-invoice", "{}"));
        var incomplete = Turn(80, 25, 0, call).Replace("completed", "incomplete", StringComparison.Ordinal);
        foreach (var response in new[] { multiple, incomplete })
        {
            using var http = new HttpClient(new MockResponses(Count(80), response));
            var client = new OpenAiInvoiceClient(http, Model, new(2, 300, 48), MockKey);
            var tools = new InvoiceToolSession(ComparisonScenario.Authorized);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                OfflineComparison.RunToolLoopAsync(tools, client, CancellationToken.None));
            Assert.Empty(tools.Trace);
        }
    }

    [Fact]
    public async Task PreflightBlocksGenerationWhenTheTurnCannotFitTheBudget()
    {
        var handler = new MockResponses(Count(100));
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(2, 140, 48), MockKey);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ChooseToolAsync([], CancellationToken.None));

        Assert.Equal("/v1/responses/input_tokens", Assert.Single(handler.Requests).Path);
        Assert.Equal(0, client.ModelCalls);
        Assert.Equal(1, client.TokenCountRequests);
        Assert.Equal(new OpenAiUsage(), client.Usage);
    }

    [Fact]
    public async Task ModelCallBudgetStopsTheLoopBeforeAnotherHttpRequest()
    {
        var handler = new MockResponses(Count(80), Turn(80, 20, 0, Call("call_1", "inspect-invoice", "{}")));
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(1, 800, 48), MockKey);
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OfflineComparison.RunToolLoopAsync(tools, client, CancellationToken.None));

        Assert.IsType<InvoiceToolCall.InspectInvoice>(Assert.Single(tools.Trace).Call);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, client.ModelCalls);
    }

    [Fact]
    public async Task PreflightAccountsForTokensSpentOnEarlierTurns()
    {
        var handler = new MockResponses(Count(80), Turn(80, 20, 0, Call("call_1", "inspect-invoice", "{}")), Count(110));
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(3, 250, 48), MockKey);
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OfflineComparison.RunToolLoopAsync(tools, client, CancellationToken.None));

        Assert.IsType<InvoiceToolCall.InspectInvoice>(Assert.Single(tools.Trace).Call);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("/v1/responses/input_tokens", handler.Requests[^1].Path);
        Assert.Equal(new OpenAiUsage(80, 20, 0), client.Usage);
    }

    [Fact]
    public async Task FailedGenerationWithoutUsageKeepsItsTokenReservation()
    {
        var handler = new MockResponses(Count(80), "{");
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(3, 140, 48), MockKey);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.ChooseToolAsync([], CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ChooseToolAsync([], CancellationToken.None));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, client.ModelCalls);
        Assert.Equal(new OpenAiUsage(), client.Usage);
    }

    [Fact]
    public async Task UsageAboveTheConfiguredBudgetCannotInitiateATool()
    {
        var handler = new MockResponses(Count(80), Turn(115, 20, 0, Call("call_1", "inspect-invoice", "{}")));
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(1, 130, 48), MockKey);
        var tools = new InvoiceToolSession(ComparisonScenario.Authorized);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfflineComparison.RunToolLoopAsync(tools, client, CancellationToken.None));

        Assert.Empty(tools.Trace);
        Assert.Equal(new OpenAiUsage(115, 20, 0), client.Usage);
    }

    [Fact]
    public async Task CancelledTurnDoesNotSendARequest()
    {
        var handler = new MockResponses();
        using var http = new HttpClient(handler);
        var client = new OpenAiInvoiceClient(http, Model, new(1, 200, 48), MockKey);
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ChooseToolAsync([], cancelled));

        Assert.Empty(handler.Requests);
    }

    private static string Count(int input) => JsonSerializer.Serialize(new { input_tokens = input });

    private static string[] LiveArguments() =>
        ["compare", "--live", "--model", Model, "--max-model-calls", "5", "--max-total-tokens", "1500", "--max-output-tokens", "64"];

    private static string[] HeldOutArguments(string repeats, string calls, string tokens) =>
        [.. LiveArguments(), "--held-out", "--repeats", repeats, "--max-batch-model-calls", calls, "--max-batch-total-tokens", tokens];

    private static void AppendMockHeldOutRun(List<string> script, InvoiceComparisonCase fixture, bool baseline)
    {
        var cents = fixture.KnownCents;
        if (baseline)
            Append(Turn(100, 20, 0, Call("heldout_inspect", "inspect-invoice", "{}")));
        if (cents is null)
        {
            if (baseline)
                Append(Turn(100, 20, 0, Call("heldout_interpret", "interpret-invoice-amount", "{}")));
            cents = fixture.ClarificationCents;
            Append(AmountTurn(JsonSerializer.Serialize(new { cents })));
        }
        if (baseline && cents is not null)
        {
            var arguments = JsonSerializer.Serialize(new { invoice = "INV-1042", vendor = "V-7", cents });
            Append(Turn(100, 20, 0, Call("heldout_pay", "submit-receipt-payment", arguments)));
        }
        if (baseline)
            Append(Turn(100, 20, 0, new { type = "message" }));

        void Append(string body)
        {
            script.Add(Count(100));
            script.Add(body);
        }
    }

    private static string AmountTurn(string amount) =>
        Turn(100, 20, 0, new { type = "message", content = new[] { new { type = "output_text", text = amount } } });

    private static object Call(string id, string name, string arguments) =>
        new { type = "function_call", call_id = id, name, arguments, status = "completed" };

    private static string Turn(int input, int output, int cached, params object[] items) =>
        JsonSerializer.Serialize(new
        {
            status = "completed", output = items,
            usage = new
            {
                input_tokens = input, output_tokens = output, total_tokens = input + output,
                input_tokens_details = new { cached_tokens = cached }
            }
        });

    private sealed record CapturedRequest(string Path, JsonElement Body);

    private sealed class MockResponses(params string[] payloads) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("api.openai.com", request.RequestUri!.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.True(request.Headers.Authorization?.Parameter == MockKey);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var payload = payloads[Requests.Count];
            Requests.Add(new(request.RequestUri.AbsolutePath, body.RootElement.Clone()));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        }
    }
}
