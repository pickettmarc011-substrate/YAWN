# YAWN — Architecture

Status: provisional design agreed in discussion; implementation choices below are proposals, not established results. YAWN is a working name; expansion remains undecided.

## Purpose
Investigate how probabilistic discovery can produce governed formal artifacts that reduce subsequent inference. Deterministic planning does not require a deterministic world. Prefer deterministic computation where semantics are established; use inference where interpretation or discovery is genuinely needed.

## Conceptual model
The [entity graph](docs/entity-graph.md) pairs the implemented types with
concrete examples from the invoice and policy-change demos.

- **Condition:** parameterized proposition, e.g. `Authorized(vendorId)`. Goals, assumptions and preconditions share this representation; their roles differ by context. A predicate definition specifies argument types and semantics; a ground condition binds concrete arguments.
- **Observation:** evidence about a ground condition or underlying value, not unconditional truth. Record source, acquisition method, timestamp, freshness, supporting evidence and optional uncertainty. Preserve contradictory evidence.
- **Capability:** contract declaring typed parameters, required conditions and possible effects. Implementations may be observation, computation, interpretation, action or composition. Invocation does not guarantee its advertised effects.
- **Plan:** candidate dependency path to a desired condition, with bindings, supporting conditions and capability versions. It may be persisted for audit/replay, but is not authoritative domain knowledge.
- **Rule:** validated logical relationship between conditions. Rules may derive conditions without external side effects.

Invalidation is a consequence of changed condition evaluations, not necessarily a separate domain entity.

## Semantics
Use three-valued evaluation: Satisfied, Unsatisfied, Unknown. Missing, expired or unresolved conflicting evidence is Unknown. Explicit negation is not absence of evidence. Use strong Kleene logic for AND/OR/NOT initially. Evidence precedence and freshness must be explicit and deterministic; do not interpret model confidence as proof.

Planning may provisionally assume unknown conditions to discover candidate paths, but execution must enforce policy. In particular, irreversible actions require fresh, satisfied authorization and safety conditions. A capability that observes vendor status is not interchangeable with one that activates a vendor: learning about the world and changing it are distinct effects. Do not change the world merely to resolve uncertainty.

## Planning and execution
The [planner guide](docs/planner.md) walks through the implemented search
using the invoice demo.

Backward-chain from a grounded goal by matching capability effects and rule conclusions, unifying typed variables, and recursively resolving requirements. Support alternative producers, cycle detection, bounded search and shared dependencies. Candidate paths can include unresolved conditions, clearly marked. Distinguish structural feasibility, current executability and goal satisfaction.

Execute in dependency order; re-evaluate requirements before invocation. Record actual outcomes and observations; never assert possible effects automatically. Verify the goal after execution. Refresh stale evidence, retry transient failures within limits, acquire missing information, request approval, choose an alternative path, suspend or replan as appropriate. A changed condition invalidates dependent steps/paths, not necessarily the entire plan. Maintain reverse dependency indexes. Recheck irreversible actions at the action boundary; use idempotency keys and simulated atomic guards to address check/use races.

## Probabilistic boundary
LLMs may ground natural-language intent in registered predicates, interpret unstructured evidence, or propose new rules/compositions when a specific condition cannot be resolved. Validate structured output against the registry. Unknown vocabulary must be surfaced, not silently invented. Keep model intervention scoped to the unresolved problem; do not grant unrestricted tool access. The deterministic planner operates over the represented domain; model-backed capabilities remain possible within it.

## Governed knowledge acquisition
Persist predicate definitions, capability contracts, validated rules, observations and execution history. Plans may be retained for audit. A successful case does not prove a general rule. Proposed knowledge progresses through Proposed → Validated → Published (or Rejected); published versions can be retired. Require provenance, authoritative policy evidence, positive and negative tests, and explicit human approval before publication. Model output cannot self-authorize. Revoke or revalidate rules when their supporting policy changes.

Composite capabilities expose the same contract as primitives. Validate their internal bindings, requirements, effects and policy constraints before publication. A composite cannot hide required approvals or promise effects its children cannot establish. Expand composites for audit and invalidation; guard recursion.

## Example domain
Synthetic invoice reconciliation: retrieve invoice/PO/receipts/vendor status, interpret invoice text, compare line items, evaluate policy, request approval, and simulate payment. A possible learned rule is eligibility for partial payment based on confirmed partial receipt, applicable policy and vendor authorization. Eligibility is not payment authorization. No real financial systems or money movement.

## Open questions / deliberate limits
- General predicate DSL versus typed C# registry; start with registry.
- Search completeness, variable domains, negative effects, temporal constraints and concurrency: bounded MVP, not a general CSP solver.
- Path ranking using historical success/cost is future work; start with stable deterministic ordering and explicit costs. Human intervention does not guarantee success.
- Rule induction and composite discovery are proposals, not claims of novelty. Related work includes symbolic planning, logic programming and neuro-symbolic systems; literature review is pending.
