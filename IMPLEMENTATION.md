# YAWN — Implementation brief for Codex

## Objective
Build a small, runnable .NET 10 console research prototype implementing ARCHITECTURE.md and the comparison in EXPERIMENT.md. Optimize for a five-minute demonstration and reproducible tests, not a generalized platform. Inspect the existing repository before modifying it. Do not publish, push or incur live API charges without user approval. No UI, database, auth, real payment integration or MCP server is required for the first milestone.

## Proposed layout
```text
Yawn.sln
src/Yawn.Core/       # predicates, evidence, contracts, planner, executor
src/Yawn.Demo/       # synthetic invoice domain and CLI
src/Yawn.OpenAI/     # model adapter and baseline agent loop
 tests/Yawn.Tests/   # unit and integration tests
fixtures/            # seeded synthetic cases and policy
results/             # generated reports (no secrets)
README.md
ARCHITECTURE.md
EXPERIMENT.md
IMPLEMENTATION.md
```
Use in-memory state and JSON/JSONL persistence where necessary. Use xUnit. Verify installed SDK and package versions rather than inventing them. Keep dependencies minimal.

## Proposed C# contracts
Names are illustrative; refine them without changing the semantics.
```csharp
public enum Truth { Unknown, Satisfied, Unsatisfied }
public enum CapabilityKind { Observe, Compute, Interpret, Act, Composite }
public sealed record PredicateDefinition(string Name, IReadOnlyList<Parameter> Parameters);
public sealed record Condition(string Predicate, IReadOnlyList<Term> Arguments, bool Negated = false);
public sealed record Observation(string Id, Condition GroundCondition, Truth Value,
    string Source, DateTimeOffset ObservedAt, DateTimeOffset? ExpiresAt,
    string EvidenceReference);
public sealed record CapabilityContract(string Id, int Version, CapabilityKind Kind,
    IReadOnlyList<Parameter> Parameters, IReadOnlyList<Condition> Requires,
    IReadOnlyList<Condition> PossibleEffects);
```
Define `Parameter` and `Term` with explicit type information, variable versus constant distinction, structural equality and canonical serialization. Do not rely on list reference equality for condition keys. Add rule definitions, bindings, plan nodes, outcome records, policy decisions and versioned registry. Grounded observations must not contain variables. Use an injected clock for deterministic tests. Keep observation evaluation separate from storage. Represent compound requirements as conjunction initially; implement OR/NOT in rule expressions with documented three-valued semantics.

## Implementation sequence
### 1. Formal core (first commit)
Implement registry validation, typed unification, ground condition keys, evidence store and three-valued evaluator. Reject invalid arity/types, unknown predicates and unsafe unbound variables. Test missing/stale/conflicting evidence, explicit negation and freshness boundaries.

### 2. Backward planner
Index producers by predicate and polarity. Starting from a ground goal, unify possible effects with goal, bind remaining variables from finite registered domains or declared inputs, recursively resolve requirements. Include observation producers for unknown conditions; do not assume action effects are actual facts. Return candidate dependency graphs with unresolved conditions, cost and explanation. Detect cycles on grounded conditions plus relevant bindings; bound depth, candidates and expansions. Stable tie-breaking. No LLM dependency. Initially use finite fixture domains, no unrestricted function terms. Report search truncation rather than claiming impossibility.

### 3. Executor and invoice demo
Implement typed handlers, policy checks, trace events, idempotency and observed outcomes. Re-evaluate conditions at invocation and before simulated payment; invalidate affected downstream nodes using dependency index. Handle retry, refresh, approval pending/denied, alternative selection and safe suspension. Never mark a goal satisfied solely because a handler returned success. Use synthetic fixtures and a shared payment guard for both strategies. Implement one composite and test expansion, recursion rejection and policy preservation.

### 4. Model boundary and comparison
Create an `IModelClient` abstraction with scripted offline implementation and live OpenAI adapter. Verify current official SDK/API documentation when implementing live adapter; use structured outputs/tool calling, configurable model, environment variable `OPENAI_API_KEY`, explicit call/token budgets, cancellation and trace accounting. Never log secrets. Implement conventional agent loop over identical tools and policies, plus bounded grounding/interpretation for YAWN. No live calls by default. If credentials or network are absent, report live experiment blocked; offline fixtures still run.

### 5. Governed learning
Implement rule proposal serialization, provenance, validation tests, approval and versioned publication. Use explicit CLI approval (or clearly labeled scripted approval in tests). Demonstrate partial-payment rule acquisition, held-out reuse and policy-version invalidation. Implement composite publication using the same governance boundary if time permits; do not imply automatic generalization is proven. Keep unknown vocabulary proposals separate from active registry.

### 6. Evaluation and public-ready packaging
Implement paired runner, seeded cases, cold/warm modes, JSONL traces and CSV summaries. Report actual token counts and cost assumptions, correctness and safety metrics. README: thesis, architecture, commands, example trace, limitations and actual results only. Add license only after user selects one. Do not push publicly without approval.

## Suggested CLI (proposed)
```sh
dotnet build
dotnet test
dotnet run --project src/Yawn.Demo -- demo --offline
dotnet run --project src/Yawn.Demo -- compare --offline --seed 42
dotnet run --project src/Yawn.Demo -- compare --live --model MODEL --seed 42
```
Live mode must require explicit opt-in and budget. CLI syntax may change; document actual commands.

## Acceptance criteria
- Clean build and tests; offline demo works without API key.
- A goal resolves through typed backward chaining without model calls in a fully represented domain.
- Unknown and false are distinct; possible effects do not become facts without evidence.
- Stale or changed authorization prevents payment and invalidates dependent execution.
- Denied/pending approval and duplicate payment are handled safely.
- Alternative producer, cycle and bounded search cases are tested.
- A composite is callable through the same contract as a primitive.
- A proposed rule cannot affect planning until validated and approved; changed policy invalidates it.
- Both strategies share tools/guards and paired fixtures; reports distinguish offline from live results.

## Instructions for the first Codex session
Read all three specs. Inspect repo and SDK. Implement stages 1–2 first, with tests and a minimal fixture demonstrating alternative paths. Run build/tests and report actual results, unresolved design issues and deviations. Then proceed to stage 3 if the core is sound. Avoid speculative abstractions and scope expansion. If an existing repo conflicts with the proposed layout, preserve its conventions and explain the adjustment. No commits/pushes unless requested; no fabricated benchmark results.
