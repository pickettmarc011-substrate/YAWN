# How the YAWN planner works

**The planner’s job is to figure out what could achieve a goal.** For an
invoice review, that means finding a route the system can take, identifying
which requirements already have evidence, and showing what still needs to
be checked. The executor then carries out the plan and verifies the outcome.

In a typical **LLM tool-calling loop**, the application gives the model a
goal and a set of tools. The model chooses a call, the application runs it,
and the result goes back to the model to decide what to do next.
[OpenAI’s tool-calling flow](https://developers.openai.com/api/docs/guides/function-calling#the-tool-calling-flow)

Before LLMs, **workflow software** could follow a process defined in advance.
For an invoice, a developer might write a receipt branch and a separate
ledger fallback. **Classical AI planners** took another approach. As early as
1971, STRIPS searched for actions that could achieve a goal using descriptions
of what those actions required and what they could change.
[The Workflow Reference Model](https://www.aiai.ed.ac.uk/project/wfmc/ARCHIVE/DOCS/refmodel/rmv1-16.html) · [Fikes and Nilsson’s STRIPS paper](https://ijcai.org/proceedings/1971/63)

YAWN uses the search approach for known procedures. A developer registers
rules and tools with their requirements and possible results. Given an
invoice and its evidence, the planner assembles routes from those pieces.
The surrounding application can still use a model for jobs such as
interpreting an ambiguous invoice.

## One invoice, two possible routes

Start with invoice **INV-1042** from vendor **V-7**. The receipt and ledger
both match. The last vendor authorization has expired, so the system still
needs to check whether V-7 is authorized. The goal for this demo is
`ReadyForReview(INV-1042)`.

The two arrows from the goal show **alternative routes**. From there, read
each arrow as **“depends on”**. Node 3 needs all three boxes it points to,
and so does node 5. The numbers match the nodes printed by the offline demo.

```mermaid
flowchart TD
    G["Goal · INV-1042 ready for review<br/>Current evidence: Unknown"]
    N3["3 · Receipt review rule<br/>receipt-review@1 · cost 0"]
    N5["5 · Ledger comparison<br/>compare-ledger@1 · cost 3"]
    N2["2 · Receipt matches INV-1042<br/>Evidence: Supported"]
    N0["0 · INV-1042 belongs to V-7<br/>Evidence: Supported"]
    N1["1 · Check vendor register for V-7<br/>check-vendor-register@1 · cost 1<br/>Authorization evidence: NotCurrent"]
    N4["4 · Ledger matches INV-1042<br/>Evidence: Supported"]
    G -->|receipt route · total 1| N3
    G -->|ledger route · total 4| N5
    N3 --> N2
    N3 --> N0
    N3 --> N1
    N5 --> N0
    N5 --> N1
    N5 --> N4
```

1. **Start at the goal and find nodes 3 and 5.** The planner has no current
   evidence that INV-1042 is ready. It finds the receipt rule and the ledger
   comparison because each declares the same result, `ReadyForReview`.
   Matching the goal fills in `INV-1042` as the invoice for both routes.
2. **Follow each route’s arrows.** Nodes **0** and **1** are shared. Node 0
   already has evidence linking INV-1042 to V-7. Node 1 is a planned
   lookup because V-7’s previous authorization is stale. The receipt
   route also needs node **2**, the receipt match. The ledger route needs
   node **4**, the ledger match. Both matches have evidence in this run.
3. **Rank the two routes.** Both routes cover all their requirements, so
   cost breaks the tie. The receipt route costs **1** for node 1. The
   ledger route costs **4** for node 1 plus the comparison at node 5.
   The tool contracts supply these weights. The receipt rule costs zero.

## See the same nodes in the demo

From the repository root, run the planning-only demo. It uses synthetic
evidence and requires no API key.

```sh
dotnet run --project src/Yawn.Demo -- demo --offline
```

Here are the key lines from that run. The dependency list for node 3
matches its arrows above. Node 5 has its own dependency list.

```text
Candidate 1: cost 1, all dependencies represented
  3: Rule receipt-review@1 -> ReadyForReview(INV-1042:invoice) (Missing)
     Dependencies: 0, 1, 2
Candidate 2: cost 4, all dependencies represented
  5: Compute compare-ledger@1 -> ReadyForReview(INV-1042:invoice) (Missing)
     Dependencies: 0, 1, 4
Goal evidence after planning: Unknown
```

**All dependencies represented** means each requirement has evidence or
a planned step. Both candidates still need node 1 to run. The vendor
register might confirm authorization or report a suspension, and only
execution can find out which. That is why the goal evidence at the bottom
of the trace is still `Unknown`.

## What changes when the receipt is missing?

```sh
dotnet run --project src/Yawn.Demo -- demo --offline --missing-receipt
```

Node **2** now has no receipt evidence and no registered step can supply
it. The planner marks that node `Unresolved`. This changes the ranking.
The ledger candidate at node **5** comes first because it still covers
every requirement. The planner ranks complete dependency graphs first,
then sorts by cost and discovery order.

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
