using Yawn.Demo;

if (args is not (["demo", "--offline"] or ["demo", "--offline", "--missing-receipt"]))
{
    Console.Error.WriteLine("""
        Choose one command:
          dotnet run --project src/Yawn.Demo -- demo --offline
          dotnet run --project src/Yawn.Demo -- demo --offline --missing-receipt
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
