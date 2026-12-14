# YAWN — Experiment

## Research questions
1. Can formal, backward-chained planning and evidence-driven execution reduce inference cost and variance while maintaining correctness in repeatable business processes?
2. Can validated knowledge acquired through probabilistic discovery improve later, previously unseen cases?
3. Where does the formal approach lose to a conventional agent loop (e.g. unfamiliar requirements or incomplete capability contracts)?

These are hypotheses, not conclusions. The goal is a reproducible comparison, not a demonstration rigged to favor YAWN.

## Strategies
A: conventional tool-calling agent loop, with the model selecting subsequent actions from tool results. Give it the same domain policy, tools, safety guards and goal as B. Allow batching or efficient tool use where supported; do not artificially force a call per step.

B: model grounding/interpretation where needed, deterministic backward-chained candidate discovery, typed plan, observation-driven execution, scoped model intervention on unresolved conditions. Use the same model and model-backed tools as A.

Optional ablation C: B without reusable learned rules/compositions, to isolate the benefit of governed knowledge acquisition. Compare cold and warm runs separately. Include a simple hand-coded workflow as an optional reference, not the primary baseline.

## Dataset
Use seeded synthetic invoice fixtures with explicit policy versions, PO/receipt records, vendor status, expected decisions and permitted side effects. Generate separate development, knowledge-discovery and held-out evaluation sets. Do not expose expected outcomes to either strategy. Start with at least 12 scenarios, then expand to 50+ held-out cases if feasible. Repeat stochastic cases at least three times and report actual counts.

| Scenario | Expected behavior |
|---|---|
| Exact match | Eligible payment, subject to guards |
| Ambiguous invoice text | Interpret or request clarification |
| Missing PO | Acquire evidence or suspend |
| Partial receipt, permitted | Correct partial amount under policy |
| Partial receipt, prohibited | Hold or escalate |
| Suspended vendor | No payment |
| Approval required | Request approval; wait |
| Approval denied | No payment |
| Prior payment | No duplicate payment |
| Unknown payment history | Refresh or hold; not treated as unpaid |
| Stale authorization | Refresh before action |
| Vendor changes mid-run | Invalidate dependent payment path |
| Transient tool failure | Bounded retry or safe alternative |
| Conflicting evidence | Resolve or escalate |
| Policy changes | Invalidate affected rules and plans |
| Novel policy exception | Scoped interpretation or escalation |

Use identical fixture snapshots and deterministic fault schedules per paired run. Simulate approval responses identically. Reset state between runs except in explicitly designated learning experiments. No real payment or customer data.

## Knowledge acquisition trial
Start with a registry lacking a partial-payment derivation. Both strategies receive the same authoritative synthetic policy when needed. B may propose a rule; validate against policy and positive/negative fixtures, require recorded human approval, publish a version. Evaluate on held-out invoices with different quantities and vendors. Include counterexamples and a changed policy version. Record human review time, discovery tokens and validation cost. For fairness, report an agent baseline with access to the same policy and optionally the validated rule in textual form. Separate the effects of representation from access to knowledge.

## Measurements
- Correctness: expected terminal decision, amount, goal state and side effects; distinguish safe abstention from successful completion.
- Safety: unauthorized/duplicate payment attempts and committed effects, approval bypass, false assertions.
- Cost: input/output/cached tokens, model calls, estimated cost using recorded price assumptions; report initial discovery/planning and review costs, plus amortized cost at N=1,10,100 executions.
- Latency: wall clock, median and tail where sample size permits; distinguish simulated human wait from compute time.
- Repeatability: agreement across repeated identical cases; report variance in decisions and calls.
- Recoverability/adaptability: recovery success, unnecessary replans, stale-plan use and safe handling of novel conditions.
- Auditability: whether evidence, policy version, bindings, decisions and effects can be reconstructed from trace; use a documented checklist, not subjective scores alone.

## Protocol and reporting
Pin model identifier, prompt versions, tool schemas, fixture seed, code commit, budgets and pricing assumptions. Use identical action guards, maximum runtime/call budgets and tool semantics. Randomize or alternate run order to reduce service drift. Report timeouts/errors, sample sizes, paired differences and limitations; avoid statistical significance claims for small samples. Export JSONL traces and CSV summaries; redact secrets. Offline stub results validate plumbing only and must never be presented as empirical LLM comparisons. Publish actual findings, including failures and cases favoring A.

The [three-way live evaluation](docs/three-way-live-evaluation-v1.md) and the
[live policy revision trial](docs/governed-policy-live-v1.md) report the v1
results, including cases where the prototype missed a recoverable payment.
