# YAWN

Imagine your company receives a $125 invoice from a vendor. You want software
to check that the invoice belongs to that vendor, confirm what you owe, and
make sure it hasn't already been paid. An authorized person still makes
the final decision on whether to approve that exact payment.

Now suppose the receipt goes missing after those checks start. Your policy
might allow the software to compare the invoice with the accounting ledger
instead. If the vendor has been suspended in the meantime, payment needs
to stop either way. The software has to decide what to check next as the
evidence changes.

YAWN is a .NET 10 research prototype that separates planning from execution.
In a tool-calling loop, a large language model (LLM) can choose the next tool
after each result. YAWN works backward from a goal and produces an explicit
plan before carrying out the planned steps. The plan records the steps, how
they depend on one another, and the rules and tools they use. The executor
checks current evidence as it goes. A model can still help interpret an
ambiguous invoice or draft a rule for review.

In the live invoice comparison, YAWN used **831 model tokens** over 30 runs
with all routes registered. The LLM tool loop used **83,671**. Excluding
calls classified as final reporting, the loop used **51,013**.
All invoices, approvals, and payments in the project are simulated.

## Follow one invoice

The demo starts with invoice `INV-1042` from vendor `V-7` and an approval
record for $125 already in place. The simulated payment still needs current
vendor authorization, evidence that the invoice is unpaid, and a completed
review. Matching the receipt and reconciling the ledger are two ways to
complete that review.

1. **Plan with what you know.** YAWN selects the receipt route first and
   keeps the ledger route as a candidate. A candidate lists the evidence
   it would need to succeed.
2. **Check again before acting.** The receipt disappears after planning.
   The payment guard checks the current evidence and blocks the first
   attempt. The ledger still has no entries.
3. **Take the fallback if its requirements hold.** The ledger balance
   matches, so YAWN tries that route. The same payment guard checks
   authorization and approval again. This time it records one payment.
   Repeating the request returns the existing payment.

If the vendor is suspended after planning, the same check blocks payment
and YAWN skips the fallback. The trace shows which requirement failed.

This invoice already has a verified amount. If an invoice lists a deposit
and leaves the balance blank, YAWN can ask the model to interpret an
accounts-payable clarification. The tool verifies the answer against the
authoritative record before using it as payment evidence.

## Try it locally

Install the .NET 10 SDK, then clone the repository and run the demo. This
command uses fixed synthetic data and requires no API key.

```sh
git clone https://github.com/pickettmarc011-substrate/YAWN.git
cd YAWN
dotnet run --project src/Yawn.Demo -- pay --offline --recover-missing-receipt
```

Look for these lines in the output. The number of ledger entries tells
you when the simulated payment actually happened.

```text
Receipt evidence removed after planning.
Blocked. Goal evidence: Unknown. Ledger entries: 0.
Ledger fallback candidate: node 10, cost 4.
Committed. Goal evidence: Satisfied. Ledger entries: 1.
Retry: Replayed. Goal evidence: Satisfied. Ledger entries: 1.
```

Add `--suspend-before-payment` to see the same scenario stop with an empty
ledger. Run `dotnet run --project src/Yawn.Demo -- pay --offline --require-approval`
to see the payment pause for approval and resume after a scripted decision.
To see the planner on its own, run
`dotnet run --project src/Yawn.Demo -- demo --offline`.
Run the test suite with `dotnet test`.

## What the live experiments found

The main comparison is between the LLM tool loop, which chooses the next
tool as results arrive, and YAWN, which builds a plan for the executor to
follow. A hand-coded workflow gives a reference point for how much model
usage ordinary branching code can save. All three shared the invoice
tools, the model-backed amount interpreter, and the payment guard.

| Strategy | Expected outcomes matched | Model tokens |
| --- | ---: | ---: |
| LLM tool-calling loop | 29/30 | 83,671 |
| YAWN | 30/30 | 831 |
| Hand-coded workflow | 30/30 | 850 |

These 30 runs per strategy cover ten synthetic cases with all routes
registered. The tool loop used about **100 times as many tokens** as YAWN.
YAWN used **99.0% fewer tokens** overall and **98.4% fewer** after
excluding calls classified as final reporting. The hand-coded reference
shows that choosing the next step in code can yield similar token savings.
In a separate test, removing the ledger route from YAWN's registry cost it
three recoverable payments. The hand-coded workflow and tool loop recovered
in all three.
[Three-way live evaluation and reproduction commands](docs/three-way-live-evaluation-v1.md)

Another experiment changed the policy. Partial payments now required an
independent warehouse count. A live model used **285 tokens** to propose a
replacement rule. It passed validation and was activated through scripted
approval. YAWN then got six held-out decisions right with zero model tokens
during replay. The direct model baseline also got six right and used 3,166
tokens. Human review time is unmeasured.
[Policy revision results and reproduction commands](docs/governed-policy-live-v1.md)

### Why keep the plan separate?

An explicit plan gives you something to inspect before actions run. For
the invoice, you can see the receipt and ledger routes, which checks
they share, and which rule or tool version each step uses. If a receipt
disappears after planning, the executor can see which route lost its
support and check whether the other candidate is still usable.

Backward planning is how YAWN builds the plan. Another planner could
produce the same kind of artifact for an executor to use.

The longer-term goal is to make those plans manageable artifacts. You
could save and compare them, trace the rules and tools that produced
them, and flag plans for revalidation when a policy or tool changes.
Today YAWN builds candidate graphs in memory and traces execution.
The policy experiment exercises validation, approval, and retirement
for rules. A persistent plan catalog is future work.

### What it takes to maintain

Token savings are one part of the cost. Developers still have to describe
what each tool can do, keep those descriptions and policy rules current,
and test how the planner behaves when they change. YAWN missed recoverable
payments when a working ledger tool was absent from its registry. The
hand-coded workflow also needs updates as procedures change. The tool
loop needs someone to maintain its tools, prompts, and guards. The trials
measured token use and outcomes. How much engineering and review time each
approach needs over repeated changes is still open.

## Explore the project

- [Entity graph](docs/entity-graph.md) shows the types and concrete examples
  for invoice evidence, plans, approvals, payments, and published rules.
- [How the planner works](docs/planner.md) introduces backward chaining
  and constraints, then follows both review routes through the demo.
- [Demo and evaluation guide](docs/running-yawn.md) covers approval, retry,
  comparisons, trace exports, and live API setup.
- [Architecture](ARCHITECTURE.md) defines how goals, rules, and observations
  fit together.
- [Experiment design](EXPERIMENT.md) describes the research questions,
  fixtures, and measures.
- [Implementation brief](IMPLEMENTATION.md) records the original milestones.
