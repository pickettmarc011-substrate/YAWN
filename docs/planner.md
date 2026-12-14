# How the YAWN planner works

The planner starts with a goal such as “invoice INV-1042 is ready for
review.” It works backward to find what could establish that goal, then
checks which of those requirements already have evidence. The result is a
set of candidate plans. Each one shows the facts it can use, the steps
that might establish missing facts, and any dependencies it could not
resolve.

Try the planning-only demo from the repository root. It runs locally with
synthetic evidence and needs no API key.

```sh
dotnet run --project src/Yawn.Demo -- demo --offline
```

## What the planner gets

| Input | In the invoice demo |
| --- | --- |
| **A concrete goal** | `ReadyForReview(INV-1042:invoice)`. The invoice ID and its type are already known. |
| **Evidence with timestamps** | The invoice belongs to vendor V-7, the receipt matches, the ledger matches, and the previous authorization has expired. |
| **Registered rules and capabilities** | A rule says when a matching receipt establishes readiness. A ledger comparison can establish readiness through another route. A vendor-register check can gather authorization evidence. |

A **rule** draws a conclusion when its conditions hold. A **capability**
describes a step the system can run, including its required conditions and
possible effects. The planner calls either one a **producer** when it can
help establish a requested condition.

## How it finds two routes

The search starts at `ReadyForReview` and follows the arrows toward its
requirements. Within each route, all three requirements must hold.

```mermaid
flowchart TD
    G["Ready for review: INV-1042"]
    R["Receipt review rule"]
    L["Ledger comparison"]
    I["Invoice belongs to V-7"]
    A["Vendor V-7 is authorized"]
    M["Receipt matches"]
    B["Ledger matches"]
    O["Read vendor register"]
    G --> R
    G --> L
    R --> I
    R --> A
    R --> M
    L --> I
    L --> A
    L --> B
    A --> O
```

1. **Check the goal.** At the start, the evidence for readiness is
   `Unknown`. The planner looks up producers whose conclusion or declared
   effect matches `ReadyForReview`.
2. **Fill in the arguments.** Both producers have a variable named
   `invoice`. Matching the goal binds it to `INV-1042`. For a variable
   still open, the planner can use an explicit input or enumerate known
   values of the required type. In this fixture the vendor domain has one
   value, `V-7`. The invoice-to-vendor evidence still has to support that
   binding.
3. **Repeat for each requirement.** The invoice-to-vendor link and the two
   matches already have evidence. Authorization is `Unknown` because the
   previous observation expired. The planner finds
   `check-vendor-register@1` as a possible source of fresh evidence and
   places that step in both candidates.
4. **Return the dependency graphs.** Both candidates represent all their
   dependencies. The receipt route costs **1** for the vendor lookup.
   The ledger route costs **4** for the same lookup plus the ledger
   comparison. These are weights defined in the contracts. The rule and
   existing evidence add zero to the cost.

## What the output tells you

The default run prints this abbreviated portion of the receipt candidate.

```text
Candidate 1: cost 1, all dependencies represented
  1: Observe check-vendor-register@1 -> Authorized(V-7:vendor) (NotCurrent)
     May acquire evidence for this condition.
  3: Rule receipt-review@1 -> ReadyForReview(INV-1042:invoice) (Missing)
     Dependencies: 0, 1, 2
Goal evidence after planning: Unknown
```

Node 3 depends on nodes 0, 1, and 2. They represent the invoice-to-vendor
link, the vendor register lookup, and the receipt match. `@1` is the
registered version of a rule or capability. `NotCurrent` describes the
authorization evidence at planning time. `Missing` describes the readiness
evidence at that same time.

**All dependencies represented** means each requirement has supporting
evidence or a planned step that could establish it. Here the vendor lookup
is still pending. During execution the register could return current
authorization, explicit suspension, or an inconclusive result. The
executor checks what actually comes back before verifying readiness.
Finding the route leaves the goal evidence `Unknown`.

## What changes when the receipt is missing?

```sh
dotnet run --project src/Yawn.Demo -- demo --offline --missing-receipt
```

There is no receipt evidence in this fixture and no registered step that
can supply it. The receipt candidate keeps an `Unresolved` node for
`ReceiptMatched`. The ledger candidate comes first even though it costs
more. The planner ranks candidates with all dependencies represented
ahead of incomplete ones, then sorts by cost and discovery order.

An absent receipt leaves the match `Unknown`. Evidence that the receipt
disagrees with the invoice can make the match `Unsatisfied`. The executor
uses that distinction when deciding whether a fallback is allowed.

## Where planning ends

Each search evaluates observations at one reference time. It reuses
identical dependency nodes, detects cycles when the same concrete
condition recurs on a path, and stops at configured depth, candidate,
and expansion limits. The default limits are 16 levels of producer depth,
20 candidates, and 2,000 expansions. The result reports any limit it hits.
Ranking applies to the candidates the search found within those bounds.

The planner reads evidence and returns candidate graphs. The executor
acquires evidence, runs steps, rechecks requirements, and verifies the
outcome. In the payment demo, the simulated ledger write establishes the
`Paid` goal after the guard passes.
[Payment walkthrough](../README.md#follow-one-invoice)

For the search and evidence semantics, see
[Planner.cs](../src/Yawn.Core/Planner.cs),
[Evidence.cs](../src/Yawn.Core/Evidence.cs), and the
[architecture notes](../ARCHITECTURE.md).
