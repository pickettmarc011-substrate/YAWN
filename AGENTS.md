# Working on YAWN

Read [ARCHITECTURE.md](ARCHITECTURE.md), [EXPERIMENT.md](EXPERIMENT.md), and
[IMPLEMENTATION.md](IMPLEMENTATION.md) before changing the architecture.
These are research specifications. Record material implementation decisions
and their rationale in the README.

- Keep the prototype deterministic where the domain semantics are known.
  Use a typed C# registry, bounded search, stable ordinal ordering, and an
  injected clock. Keep the core independent of invoice fixtures and model SDKs.
- Preserve the distinction between evidence, candidate paths, and effects
  actually established. Unknown includes missing, stale, and conflicting
  evidence. Explicit negative evidence has its own meaning. Use strong
  Kleene logic for compound conditions.
- Treat observation and action as different capabilities. Require fresh
  authorization, approval, and safety evidence at any future irreversible
  action boundary. Synthetic fixtures are the only domain data in scope.
- Keep published contracts and rule versions traceable. A future learned rule
  requires policy-backed validation, counterexamples, provenance, and recorded
  human approval before use.
- Keep empirical claims tied to reproducible paired trials with identical
  fixtures, tools, and safety guards. Offline examples test implementation
  behavior. Live calls require explicit opt-in and budgets.
- Keep stages 1 and 2 in memory and offline. Build and run the xUnit tests
  before committing. Add infrastructure only when the current milestone
  requires it.
