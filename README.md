# YAWN

YAWN investigates whether governed, formal knowledge can reduce repeated
inference in business processes. This .NET 10 prototype implements the typed
formal core and backward planner (stages 1 and 2). The synthetic invoice
example demonstrates planning behavior. Empirical model comparisons are
future work.

## Run locally

From the repository root with the .NET 10 SDK:

```sh
dotnet build
dotnet test --no-build
dotnet run --project src/Yawn.Demo -- demo --offline
dotnet run --project src/Yawn.Demo -- demo --offline --missing-receipt
```

The fixture has a fixed timestamp and an expired vendor authorization.
The planner finds two routes to `ReadyForReview(INV-1042)` through a
receipt-based rule and a ledger-based computation. Both include a candidate
vendor-register check. With `--missing-receipt`, the receipt route reports an
unresolved condition and the ledger route remains structurally resolved.
The CLI prints node dependencies, producer versions, bindings, and current
evidence. In both cases goal evidence is `Unknown` after planning.

## Semantics and implementation decisions

- The C# registry validates predicate signatures, nominal types, and binding
  sources. Constants use exact, ordinal strings tagged with a registered type.
  A finite domain constrains planner enumeration. Concrete goals, observations,
  and explicit inputs may carry other values of the same type. This lets
  fixtures bound search without closing the predicate vocabulary over a fixed
  list of entities.
- Evidence is append-only in memory. A record contributes during
  `[ObservedAt, ExpiresAt)`; a missing expiry leaves the upper bound open.
  Fresh decisive claims have equal precedence, contradictory claims yield
  `Unknown`, and inconclusive claims abstain. This conservative policy keeps
  conflicting sources visible. Compound evaluation uses strong Kleene logic.
- The registry selects one active version per capability or rule ID. Rules in
  this milestone are authored with the fixture. A rule's conclusion is a
  planning target supported by its premise, and planning leaves the evidence
  store untouched. The governance lifecycle and composite capabilities belong
  to later stages.
- The planner uses predicate and polarity to index possible producers. It
  matches typed effects, then fills remaining variables from supplied inputs
  or ordinally enumerated finite domains. It merges identical subplans within
  a candidate graph. A repeated signed ground condition on an ancestor path
  is a cycle. Extra producer-local bindings affect dependencies but cannot
  change the repeated proposition.
- Depth-first search enumerates a deterministic prefix under the configured
  budgets. The returned prefix is ordered by structural resolution, then
  graph cost and discovery order. A cutoff is reported explicitly. The
  planner makes no guarantee of globally cheapest paths or of execution
  success. Structural resolution means that every dependency has supporting
  evidence or a proposed producer. Executability and policy checks belong at
  the execution boundary.
- The solution uses the .NET 10 SDK's `.slnx` format. The fixture lives in
  `Yawn.Demo` as typed C# so the example requires only the SDK and has no
  fixture loading or persistence layer. The tests use xUnit.

The complete research design and implementation sequence are in
[ARCHITECTURE.md](ARCHITECTURE.md), [EXPERIMENT.md](EXPERIMENT.md), and
[IMPLEMENTATION.md](IMPLEMENTATION.md).
