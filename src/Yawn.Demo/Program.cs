using Yawn.Core;
using Yawn.Demo;

if (args is ["learn", "--policy-change", ..])
    return await PartialPolicyChangeTrial.RunCommandAsync(args, Console.Out, Console.Error);

if (args is ["learn", ..])
    return PartialLearningTrial.RunCommand(args, Console.Out, Console.Error);

var tracePath = args is ["compare", .., "--trace", var traceFile] ? traceFile : null;
if (tracePath is not null)
    args = args[..^2];
if (args is ["compare", "--live", ..] or ["compare", "--offline"] or ["compare", "--offline", "--held-out"]
    or ["compare", "--offline", "--route-change"] or ["compare", "--offline", "--evaluation"])
{
    try
    {
        using var file = tracePath is null ? null :
            new StreamWriter(new FileStream(tracePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        var trace = file is null ? null : new ComparisonTraceWriter(file);
        if (args is ["compare", "--live", ..])
            return await RunLiveAsync(args, trace);

        var evaluation = args is ["compare", "--offline", "--evaluation"];
        var routeChange = args is ["compare", "--offline", "--route-change"];
        var threeWay = routeChange || evaluation;
        var heldOut = evaluation ? HeldOutFixtures.LoadEvaluation() : args.Length == 3 ? HeldOutFixtures.Load(routeChange) : null;
        var cases = heldOut?.Cases ?? Enum.GetValues<ComparisonScenario>().Select(InvoiceComparisonCase.BuiltIn).ToArray();
        trace?.Start("offline", heldOut?.Version ?? "development-v1", strategiesPerCase: threeWay ? 3 : 2);
        Console.WriteLine("Offline comparison with scripted tool choices.");
        var passed = true;
        foreach (var testCase in cases)
        {
            trace?.WriteCase(testCase);
            var trial = await OfflineComparison.RunAsync(testCase, includeWorkflow: threeWay);
            var expected = heldOut?.Expectations[testCase.Id];
            Console.WriteLine();
            Console.WriteLine(testCase.Title);
            foreach (var strategy in trial.Strategies)
            {
                PrintComparisonRun(strategy);
                trace?.WriteRun(testCase.Id, strategy, expected);
                if (expected is not null)
                {
                    var matches = expected.Matches(strategy);
                    passed &= matches;
                    Console.WriteLine($"    Held-out expectation: {(matches ? "matched" : "mismatch")}");
                }
            }
        }
        return passed ? 0 : 1;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
    {
        Console.Error.WriteLine(exception.Message);
        return 2;
    }
}

if (args is ["pay", "--offline"] or ["pay", "--offline", "--suspend-before-payment"]
    or ["pay", "--offline", "--require-approval"] or ["pay", "--offline", "--require-approval", "--deny-approval"]
    or ["pay", "--offline", "--recover-missing-receipt"]
    or ["pay", "--offline", "--recover-missing-receipt", "--suspend-before-payment"]
    or ["pay", "--offline", "--retry-vendor-read"]
    or ["pay", "--offline", "--retry-vendor-read", "--vendor-read-outage"]
    or ["pay", "--offline", "--retry-vendor-read", "--suspend-before-payment"])
{
    var clock = new FixtureClock(InvoiceFixture.PlanningTime);
    const long cents = 12_500;
    const string request = "demo-payment-1";
    var facts = PaymentFacts.At(clock.Now, cents);
    var approvalWorkflow = args.Length >= 3 && args[2] == "--require-approval";
    var recovery = args.Length >= 3 && args[2] == "--recover-missing-receipt";
    var vendorRetry = args is ["pay", "--offline", "--retry-vendor-read", ..] ? args[^1] switch
    {
        "--vendor-read-outage" => new VendorRetrySchedule(3, [1, 2, 3]),
        "--suspend-before-payment" => new VendorRetrySchedule(3, []),
        _ => new VendorRetrySchedule(3, [1])
    } : null;
    var payment = new PaymentFixture(clock, approvalWorkflow ? facts with { Approval = null } : facts);
    var planning = payment.Plan(cents);
    var candidate = PaymentFixture.FindPaymentCandidate(planning, InvoiceFixture.ReceiptRuleId);
    Console.WriteLine($"Goal: {payment.Goal}");
    Console.WriteLine($"Receipt-based payment candidate: node {candidate.RootId}, cost {candidate.Cost}");
    clock.Now = clock.Now.AddMinutes(1);
    if (recovery)
    {
        payment.Facts = payment.Facts with { ReceiptAvailable = false };
        Console.WriteLine("Receipt evidence removed after planning.");
    }
    if (args[^1] == "--suspend-before-payment")
    {
        var existing = payment.Facts;
        payment.Facts = existing with
        {
            Authorization = existing.Authorization with
            {
                Id = "vendor-suspended",
                EvidenceReference = "synthetic-payment-fixture/vendor-suspended",
                Value = Truth.Unsatisfied,
                ObservedAt = clock.Now
            }
        };
    }

    PaymentResult attempt;
    if (recovery)
    {
        var path = payment.ExecuteWithRecovery(planning, request);
        attempt = path.ReceiptAttempt;
        PrintPaymentAttempt(attempt);
        if (path.LedgerAttempt is { } ledger)
        {
            candidate = PaymentFixture.FindPaymentCandidate(planning, InvoiceFixture.LedgerId);
            Console.WriteLine($"Ledger fallback candidate: node {candidate.RootId}, cost {candidate.Cost}.");
            attempt = ledger;
            PrintPaymentAttempt(attempt);
        }
        else
            Console.WriteLine("No ledger fallback attempted.");
    }
    else
    {
        attempt = payment.Execute(candidate, request, vendorRetry);
        PrintPaymentAttempt(attempt);
    }
    if (attempt.Outcome == PaymentOutcome.AwaitingApproval && attempt.Approval is { } pending)
    {
        var waiting = payment.Execute(candidate, request);
        Console.WriteLine($"Rerun: {waiting.Outcome}. Approval: {waiting.Approval?.Id}. Ledger entries: {waiting.LedgerCount}.");
        clock.Now = clock.Now.AddMinutes(1);
        var decision = args.Length == 4 ? ApprovalStatus.Denied : ApprovalStatus.Approved;
        var recorded = payment.DecideApproval(pending.Id, decision, "scripted-demo-reviewer");
        Console.WriteLine($"Decision: {recorded.Status} for {recorded.Id} by {recorded.Reviewer} at {recorded.DecidedAt:O}.");
        attempt = payment.Execute(candidate, request);
        PrintPaymentAttempt(attempt);
    }
    if (attempt.Outcome == PaymentOutcome.Committed)
    {
        var retry = payment.Execute(candidate, request);
        Console.WriteLine($"Retry: {retry.Outcome}. Goal evidence: {retry.GoalEvidence.Value}. Ledger entries: {retry.LedgerCount}.");
    }
    return 0;
}

if (args is ["execute", "--offline"] or ["execute", "--offline", "--suspended-vendor"]
    or ["execute", "--offline", "--composite"] or ["execute", "--offline", "--composite", "--suspended-vendor"]
    or ["execute", "--offline", "--composite", "--missing-receipt"])
{
    var suspended = args[^1] == "--suspended-vendor";
    var composite = args is ["execute", "--offline", "--composite", ..];
    var clock = new FixtureClock(InvoiceFixture.PlanningTime);
    var scenario = new InvoiceFixture(missingReceipt: args[^1] == "--missing-receipt", clock, includeComposite: composite);
    var candidate = composite ? scenario.FindReviewPlan(InvoiceFixture.ReceiptCompositeId) : scenario.FindReceiptPlan();
    clock.Now = clock.Now.AddMinutes(1);
    var review = scenario.Executor.Execute(candidate, _ => suspended ? Truth.Unsatisfied : Truth.Satisfied);
    Console.WriteLine($"Goal: {scenario.Goal}");
    Console.WriteLine($"Receipt candidate: node {candidate.RootId}, cost {candidate.Cost}");
    if (review.Expansion is { } expansion)
    {
        Console.WriteLine($"Composite {expansion.Composite.ProducerId}@{expansion.Composite.ProducerVersion}: " +
            $"child nodes {expansion.Observer.Id}, {review.Producer.Id}.");
        var childStatus = review.VendorObservation is null ? "skipped" : "observed";
        Console.WriteLine($"Child {expansion.Observer.ProducerId}@{expansion.Observer.ProducerVersion}: {childStatus}.");
    }
    if (review.VendorObservation is { } observation)
    {
        Console.WriteLine($"Observed {observation.GroundCondition}: {observation.Value}");
        Console.WriteLine($"  {observation.Id}, {observation.Source}, {observation.ObservedAt:O} to {observation.ExpiresAt:O}");
    }
    foreach (var check in review.Prerequisites)
    {
        var evidence = check.Evidence.CurrentObservationIds.Count == 0 ? "" :
            $"; evidence: {string.Join(", ", check.Evidence.CurrentObservationIds)}";
        Console.WriteLine($"Rechecked node {check.NodeId}: {check.Condition} is {check.Evidence.Value} " +
            $"({check.Evidence.Status}{evidence})");
    }
    Console.WriteLine($"Rule {review.Producer.ProducerId}@{review.Producer.ProducerVersion}: premise {review.Requirements}");
    if (review.InvalidatedNodeId is { } nodeId)
    {
        if (review.Expansion is { } failedComposite)
            Console.WriteLine($"Composite node {failedComposite.Composite.Id} blocked by child node {nodeId}.");
        Console.WriteLine($"Stopped at {review.CheckedAt:O}: node {nodeId} invalidated. Goal unverified.");
    }
    else
        Console.WriteLine($"Verified at {review.CheckedAt:O}: {review.Producer.Condition}");
    return 0;
}

if (args is not (["demo", "--offline"] or ["demo", "--offline", "--missing-receipt"]))
{
    Console.Error.WriteLine("""
        Choose one command:
          dotnet run --project src/Yawn.Demo -- demo --offline
          dotnet run --project src/Yawn.Demo -- demo --offline --missing-receipt
          dotnet run --project src/Yawn.Demo -- execute --offline
          dotnet run --project src/Yawn.Demo -- execute --offline --suspended-vendor
          dotnet run --project src/Yawn.Demo -- execute --offline --composite
          dotnet run --project src/Yawn.Demo -- execute --offline --composite --suspended-vendor
          dotnet run --project src/Yawn.Demo -- execute --offline --composite --missing-receipt
          dotnet run --project src/Yawn.Demo -- pay --offline
          dotnet run --project src/Yawn.Demo -- pay --offline --suspend-before-payment
          dotnet run --project src/Yawn.Demo -- pay --offline --require-approval
          dotnet run --project src/Yawn.Demo -- pay --offline --require-approval --deny-approval
          dotnet run --project src/Yawn.Demo -- pay --offline --recover-missing-receipt
          dotnet run --project src/Yawn.Demo -- pay --offline --recover-missing-receipt --suspend-before-payment
          dotnet run --project src/Yawn.Demo -- pay --offline --retry-vendor-read
          dotnet run --project src/Yawn.Demo -- pay --offline --retry-vendor-read --vendor-read-outage
          dotnet run --project src/Yawn.Demo -- pay --offline --retry-vendor-read --suspend-before-payment
          dotnet run --project src/Yawn.Demo -- compare --offline
          dotnet run --project src/Yawn.Demo -- learn --offline
          dotnet run --project src/Yawn.Demo -- learn --offline --scripted-approval --record learning-trial.json
          dotnet run --project src/Yawn.Demo -- learn --policy-change --offline --scripted-approval
          dotnet run --project src/Yawn.Demo -- compare --offline --held-out --trace held-out.jsonl
          dotnet run --project src/Yawn.Demo -- compare --offline --route-change --trace route-change.jsonl
          dotnet run --project src/Yawn.Demo -- compare --live --model $env:YAWN_LIVE_MODEL --max-model-calls 5 --max-total-tokens 12000 --max-output-tokens 512
          dotnet run --project src/Yawn.Demo -- compare --live --model $env:YAWN_LIVE_MODEL --max-model-calls 5 --max-total-tokens 12000 --max-output-tokens 1024 --held-out --repeats 3 --max-batch-model-calls 90 --max-batch-total-tokens 90000 --trace live-held-out.jsonl
        """);
    return 2;
}

var fixture = new InvoiceFixture(missingReceipt: args.Length == 3);
var result = fixture.Planner.Find(fixture.Goal);
Console.WriteLine($"Goal: {fixture.Goal}");
Console.WriteLine($"Evidence at {result.AsOf:O}: {result.GoalEvidence.Value}");
Console.WriteLine($"Search: {result.Expansions} expansions, {result.Candidates.Length} candidates");
if (result.LimitsReached.Length > 0)
    Console.WriteLine($"Search truncated: {string.Join(", ", result.LimitsReached)}");

for (var i = 0; i < result.Candidates.Length; i++)
{
    var candidate = result.Candidates[i];
    var status = candidate.StructurallyResolved ? "all dependencies represented" : "unresolved dependencies";
    Console.WriteLine();
    Console.WriteLine($"Candidate {i + 1}: cost {candidate.Cost}, {status}");
    foreach (var node in candidate.Nodes)
    {
        var producer = node.ProducerId is null ? "" : $" {node.ProducerId}@{node.ProducerVersion}";
        var kind = node.CapabilityKind?.ToString() ?? node.Kind.ToString();
        var bindings = string.Join(", ", node.Bindings.Select(pair => $"{pair.Key}={pair.Value.Value}"));
        Console.WriteLine($"  {node.Id}: {kind}{producer} -> {node.Condition} ({node.CurrentEvidence.Status})");
        Console.WriteLine($"     {node.Explanation}");
        if (node.Dependencies.Length > 0)
            Console.WriteLine($"     Dependencies: {string.Join(", ", node.Dependencies)}");
        if (bindings.Length > 0)
            Console.WriteLine($"     Bindings: {bindings}");
        if (node.CurrentEvidence.CurrentObservationIds.Count > 0)
            Console.WriteLine($"     Current evidence: {string.Join(", ", node.CurrentEvidence.CurrentObservationIds)}");
    }
}

Console.WriteLine();
Console.WriteLine($"Goal evidence after planning: {fixture.Evaluator.Evaluate(fixture.Goal).Value}");
return 0;

static void PrintPaymentAttempt(PaymentResult attempt)
{
    foreach (var read in attempt.VendorReads)
    {
        var detail = read.Observation is { } observation
            ? $"{observation.GroundCondition} is {observation.Value} ({observation.Id})"
            : "transient failure";
        Console.WriteLine($"Vendor read {read.Number} at {read.At:O}: {detail}.");
    }
    if (attempt.Outcome == PaymentOutcome.Suspended)
        Console.WriteLine($"Payment suspended at {attempt.CheckedAt:O} before invoking the payment guard.");
    else
        Console.WriteLine($"Guard at {attempt.CheckedAt:O} for {attempt.Payment.ProducerId}@{attempt.Payment.ProducerVersion}");
    foreach (var check in attempt.Checks)
    {
        var evidence = check.EvidenceIds.Count == 0 ? "" : $"; evidence: {string.Join(", ", check.EvidenceIds)}";
        Console.WriteLine($"  {check.Condition}: {check.Value} ({check.Basis}{evidence})");
    }
    if (attempt.Approval is { Status: ApprovalStatus.Pending } pending)
        Console.WriteLine($"Approval request: {pending.Id} pending for {pending.Scope}.");
    if (attempt.Review is { InvalidatedNodeId: { } reviewId } review)
    {
        Console.WriteLine($"Review node {reviewId} invalidated.");
        foreach (var check in review.Prerequisites.Where(check => check.Evidence.Value != Truth.Satisfied))
            Console.WriteLine($"  {check.Condition}: {check.Evidence.Value} ({check.Evidence.Status})");
    }
    if (attempt.InvalidatedNodeId is { } id)
        Console.WriteLine($"Payment node {id} invalidated.");
    else if (attempt.Entry is { } entry)
        Console.WriteLine($"Simulated payment: {entry.Cents} USD cents for {entry.Invoice.Value} ({entry.RequestKey}).");
    Console.WriteLine($"{attempt.Outcome}. Goal evidence: {attempt.GoalEvidence.Value}. Ledger entries: {attempt.LedgerCount}.");
}

static void PrintComparisonRun(ComparisonRun run)
{
    var payment = run.TerminalPayment;
    Console.WriteLine($"  {run.Strategy}: {run.Decision}, goal {payment?.GoalEvidence.Value ?? Truth.Unknown}, " +
        $"tool calls {run.Trace.Length}, ledger writes {run.LedgerWrites}.");
    foreach (var entry in run.Trace)
    {
        if (entry.Interpretation is { } interpretation)
        {
            Console.WriteLine($"    interpret-invoice-amount: {interpretation.Status}");
            if (interpretation.Clarification is { } clarification && entry.Invoice?.Cents is { } cents)
                Console.WriteLine($"      {cents} USD cents, evidence: {clarification.Id}");
        }
        else if (entry.Invoice is { } invoice)
        {
            var amount = invoice.Cents is { } cents ? $"{cents} USD cents" : "amount unverified";
            Console.WriteLine($"    inspect-invoice: {invoice.Invoice.Value}, {invoice.Vendor.Value}, {amount}");
        }
        if (entry.Payment is { } attempt)
        {
            var tool = entry.Call is InvoiceToolCall.SubmitLedgerPayment ? "submit-ledger-payment" : "submit-receipt-payment";
            Console.WriteLine($"    {tool}: {attempt.Outcome} at {attempt.CheckedAt:O}");
            if (attempt.Checks.FirstOrDefault(check => check.Condition.Predicate == "Authorized") is { } authorization)
                Console.WriteLine($"      Authorization {authorization.Value}, evidence: {string.Join(", ", authorization.EvidenceIds)}");
        }
    }
    if (run.PlannerExpansions is { } expansions)
        Console.WriteLine($"    Planner expansions: {expansions}");
}

static async Task<int> RunLiveAsync(string[] args, ComparisonTraceWriter? trace)
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, signal) =>
    {
        signal.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancel;
    try
    {
        return await LiveComparison.RunCommandAsync(args, Console.Out, Console.Error, cancellation.Token, trace: trace);
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }
}
