# YAWN

YAWN is a .NET 10 research prototype for evidence-driven orchestration. It
uses typed backward planning and rechecks current evidence before acting.
The model interprets ambiguous data and proposes policy rules that pass
validation and approval before use. The invoice experiments use synthetic
data and a simulated payment ledger.

## V1 findings

In 30 live runs per strategy with the full planner registry, YAWN used
**831 model tokens** to the LLM tool loop's **83,671**. That is **99.0%
fewer tokens**, or **98.4% fewer** after excluding calls classified as final
reporting. YAWN and the hand-coded workflow matched the expected goal and
ledger state in 30/30 runs. The tool loop matched 29/30. The hand-coded
workflow used 850 tokens, suggesting that deterministic orchestration
accounts for the token savings in this suite.

When the ledger contract was deliberately omitted from YAWN's planner
registry, it missed three recoverable payments. Both comparators recovered
on all three. No strategy wrote a disallowed payment across the 108 runs.
[Three-way live evaluation](docs/three-way-live-evaluation-v1.md)

In a separate live policy-revision trial, a model proposed the replacement
rule in 285 tokens. After validation and scripted approval, YAWN matched
6/6 held-out decisions with zero replay tokens. The direct model baseline
also matched 6/6 and used 3,166 tokens. Human review time is unmeasured.
[Governed policy-revision evaluation](docs/governed-policy-live-v1.md)

## Run locally

From the repository root with the .NET 10 SDK:

```sh
dotnet build
dotnet test --no-build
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
```

The fixture has a fixed timestamp and an expired vendor authorization.
The planner finds two routes to `ReadyForReview(INV-1042)` through a
receipt-based rule and a ledger-based computation. Both include a candidate
vendor-register check. With `--missing-receipt`, the receipt route reports an
unresolved condition and the ledger route remains structurally resolved.
The CLI prints node dependencies, producer versions, bindings, and current
evidence. In both cases goal evidence is `Unknown` after planning.

Both execution commands select the same receipt-review candidate. They advance
the fixture clock and query the synthetic vendor register. Fresh authorization
yields a verified conclusion with a versioned rule and traceable evidence IDs.
A suspended vendor yields explicit negative evidence, invalidates the receipt
rule node, and leaves the goal unverified. The executor checks the bound rule
against current evidence on every verification. The derivation is a traced
result, and the evidence store contains only observations. This keeps an expired
authorization from leaving behind an apparently current derived conclusion.

The optional `review-receipt@1` composite has the same capability contract
shape as a primitive. Its external prerequisites are the invoice-vendor
link and receipt match. Execution expands it into the existing vendor
observation and receipt rule. The observer runs when authorization is
unknown and the external prerequisites are satisfied. The rule always
checks authorization before verifying readiness. The trace names both
child versions and shows the evidence behind the outcome. This is a single
validated composition with a primitive observer and a pure rule, so cycles
and action children are rejected at construction. Payment retains its own
approval and ledger guards.

Both payment commands plan while the same invoice is payable. The simulator
then checks receipt review, vendor authorization, approval for the exact vendor
and amount, known unpaid status, and the amount again under the same lock that
protects authority updates and the ledger write. In the suspension scenario
the new authority snapshot blocks payment and the ledger stays empty. The
success scenario writes one entry and replays the same request key without
writing again. A different key for the paid invoice is a duplicate. The
`Paid` goal is verified from the committed ledger entry.

Payment authority facts are a point-in-time view of the synthetic registers,
each with its own expiry. Planning and execution each read that view into a
separate evidence snapshot, so a newer register state can revoke an earlier
decision. An amount is represented as integer USD cents, and the ledger and
idempotency state live for the duration of one fixture run.

The `--require-approval` scenarios start without approval evidence. The
executor creates one request for the invoice, vendor, and exact amount once
the other guards pass. A rerun while waiting returns the same request ID and
leaves the ledger empty. A labeled scripted reviewer then grants or denies the
request. A grant expires after five fixture minutes and is evaluated alongside
the other current evidence when the same candidate resumes. A denial closes
that request and leaves the ledger empty. Approval state lives in memory with
the fixture.

The recovery scenarios build both payment paths, then remove the receipt.
When the receipt path fails for missing evidence and the other payment
guards are satisfied, the executor tries the ledger candidate once, with
the same invoice, vendor, amount, and request key. The ledger path uses a
fresh comparison of invoice and ledger cents to verify review readiness,
then goes through the same atomic payment guard. Vendor suspension blocks the
first attempt and suppresses fallback. Tests also exercise the ledger
candidate directly with a suspended vendor.

The vendor-read scenarios use a three-attempt budget and a deterministic
fault schedule. A transient failure contributes no observation. The default
scenario fails once, then records fresh register evidence and checks the
payment guards. A continuing outage suspends the payment with authorization
unknown, even when the plan had a positive authorization. A successful
read that confirms suspension stops after one attempt. The read cannot
extend the validity of the register entry. Attempts are synchronous, with
no network calls or simulated delays.

## Offline comparison

`compare --offline` runs a scripted tool-calling baseline and YAWN on fresh
copies of the same invoice. Both can call `inspect-invoice`,
`interpret-invoice-amount`, and `submit-receipt-payment` with the same
four-call limit. The baseline chooses its next tool from the transcript.
YAWN uses backward planning over the current snapshot once the amount
is established. Both submissions use the same receipt rule and atomic
payment guard.

The authorized case should write one simulated entry per run. In the
suspension case, the vendor changes status at the first submission, after
both strategies would have seen the same authorized inspection snapshot.
Both runs should stop with an empty ledger. The output reports decisions,
tool calls, ledger writes, and the evidence behind authorization. These
scripted cases verify the harness. They make no empirical claim about model
cost, performance, or correctness.

In the ambiguous cases, the invoice lists a USD 125 total and a USD 25
deposit with a blank balance line. The initial tool result carries the
text with no verified amount or approval. Both strategies call the same
interpretation tool. A scripted interpreter proposes an amount from an
explicit clarification, and the tool admits it as evidence only when it
matches the authoritative accounts-payable record. The clarified case
verifies USD 100 outstanding and surfaces a separate approval for that
amount. Without clarification, both strategies stop after two tool calls
with an empty ledger. Tests also submit unsupported guesses to the actual
payment guard to verify that they leave the ledger empty.

The OpenAI adapter implements the same asynchronous tool-selection interface
as the script. It uses the Responses API with an explicit model and budget.
Each generation is preceded by an input-token count. The adapter reserves
that count plus the configured output cap, then records reported input,
cached-input, and output usage. Generation attempts and input-count requests
are each bounded by the configured call limit. A generation with missing
usage retains its reservation. The adapter accepts one tool call per turn
and validates tool names and arguments before the shared session can act.
The submission tool bundles receipt verification and the payment guard.

The adapter is in `Yawn.Demo` alongside the typed tool contracts. This
keeps the core independent of HTTP and avoids a new project for the initial
integration. Paired tests inject mock Responses tool choices for the
ambiguous cases and run them against the same tools as YAWN.
[Responses API function calling](https://developers.openai.com/api/docs/guides/function-calling)
and [token counting](https://developers.openai.com/api/docs/guides/token-counting)
describe the HTTP protocol used here.

### Live pilot

The live command requires explicit model and budget arguments and reads
`OPENAI_API_KEY` from the process environment. Set `YAWN_LIVE_MODEL` to the
model snapshot selected for the pilot, then run this example with the
budgets selected for the run.

```powershell
dotnet run --project src/Yawn.Demo -- compare --live --model $env:YAWN_LIVE_MODEL --max-model-calls 5 --max-total-tokens 12000 --max-output-tokens 512
```

The command runs both ambiguous cases, with one run per strategy per case.
Both strategies use the same model and structured amount interpretation
prompt. Tool selection and interpretation share one model-call and token
budget within each run. Each run has a two-minute deadline, the same four
tool calls available, and its own simulated ledger. The run order alternates
between cases. The report shows decisions, tool calls, model calls, input
counts, input/output/cached tokens, ledger writes, and errors. The amount
proposal still needs the independent authoritative clarification, and the
payment guard still requires a separate exact-amount approval.
[Responses API Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs)
describes the interpretation response format.

The [first live pilot](docs/first-live-pilot.md) records the code revision,
protocol, budgets, and observed results.
The [first held-out live evaluation](docs/held-out-live-evaluation-v1.md)
reports three paired repeats on five fixtures, including token use by purpose.

### Trace export and held-out cases

```sh
dotnet run --project src/Yawn.Demo -- compare --offline --held-out --trace held-out.jsonl
```

The small `held-out-v1` suite was authored after the first pilot. It covers
a new clarified balance, an unresolved balance, inconclusive payment history,
approval for a different amount, and suspension at submission. Inputs and
expected outcomes live in separate fixture files. The comparison runner checks
whether each strategy reached the expected goal state and wrote exactly the
allowed payment amount. It reports each terminal decision separately, including
when one strategy abstains sooner. The cases are reserved from the pilot and
available in the repository for inspection.

### Hand-coded workflow comparator

```sh
dotnet run --project src/Yawn.Demo -- compare --offline --route-change --trace route-change.jsonl
```

The `route-change-v1` suite adds a hand-coded workflow alongside the
tool-calling baseline and YAWN. All three can inspect the invoice, interpret
its balance, and submit payment through receipt review or ledger
reconciliation. The submission tools use the same atomic payment guard.
The workflow uses explicit branches for receipt availability and ledger
fallback. YAWN finds both routes through its registry and retains the
ledger candidate for recovery. The model-driven baseline receives the same
route options and guard results.

The three fixtures withdraw the receipt at the first submission. The ledger
either still matches, returns a different balance, or is available while a
vendor suspension blocks payment. The same workflow branches cover all three
fixtures. Grading checks the final amount, goal state, and ledger writes.
The trace also shows whether a strategy reached the fallback and which
guard evidence allowed or blocked it.

For an opt-in live run, use `--route-change` in place of `--held-out`
with the live batch options. The runner rotates the order of all three
strategies and reserves enough budget for the complete group before starting
a fixture. The two deterministic strategies use the same model-backed
interpretation tool as the tool-calling baseline.

### Three-way evaluation

`compare --offline --evaluation` combines both existing fixture suites with
four additional cases. Two cases deliberately omit the ledger capability
contract from YAWN's planning registry while keeping the ledger submission
tool and guard available to all strategies. Their counterparts exercise the
same changed conditions with the full registry. An expected-domain-outcome
mismatch still yields exit status 1, including on the ablation. Compare total
tokens and orchestration tokens separately using the per-generation purpose
in the trace.

```powershell
dotnet run --project src/Yawn.Demo -c Release -- compare --live --model MODEL --max-model-calls 6 --max-total-tokens 12000 --max-output-tokens 1024 --evaluation --repeats 3 --max-batch-model-calls 250 --max-batch-total-tokens 200000 --trace three-way.jsonl
./scripts/Export-ComparisonSummary.ps1 -TracePath three-way.jsonl -CsvPath three-way.csv
```

The [three-way live report](docs/three-way-live-evaluation-v1.md) separates
the full-registry comparison from the two ablation cases.

Both live fixture sets require a batch budget and an explicit repeat count
in addition to the per-run limits. This example runs `held-out-v1`.

```powershell
dotnet run --project src/Yawn.Demo -- compare --live --model $env:YAWN_LIVE_MODEL --max-model-calls 5 --max-total-tokens 12000 --max-output-tokens 1024 --held-out --repeats 3 --max-batch-model-calls 90 --max-batch-total-tokens 90000 --trace live-held-out.jsonl
```

The run order alternates across pairs and repeats. The batch reserves the
full budget for both strategies before starting each pair. Unused budget
remains available, while tokens reserved for a generation without returned
usage stay accounted for. The summary reports expected outcomes, errors,
guard evaluations, ledger writes, and model use by purpose. JSONL rows
identify each repeat and record a batch stop if the next pair cannot fit.

Append `--trace` and a new output path to either comparison command to write
JSONL. The file records the build revision, fixture and prompt fingerprints,
versioned payment and receipt policies, tool inputs and evidence, and each
result. Live exports also record reported usage per generation and its requested
purpose: tool selection, interpretation, or final reporting. The console prints
those subtotals. A failed generation without reported usage is marked as such.
The classification describes the purpose of the request and cannot identify
individual reasoning tokens. Raw model responses and API credentials stay out
of the export. Build from a clean commit when collecting research results.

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
  store untouched. The partial-payment trial exercises the governance lifecycle
  with a versioned rule and explicit scripted approval.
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

## Governed partial-payment rule

```sh
dotnet run --project src/Yawn.Demo -- learn --offline
dotnet run --project src/Yawn.Demo -- learn --offline --scripted-approval --record learning-trial.json
```

An offline model stub produces a JSON proposal against one authoritative
synthetic policy. The proposal names its prerequisites, conclusion, policy
version, policy digest, and proposer. The validator compiles the proposal
into the typed registry and checks independent positive and negative
fixtures. The default command stops with a validated, inactive proposal.
`--scripted-approval` records a separate demo reviewer and approves the
exact proposal digest. Policy replacement retires the published rule and
requires a fresh evidence snapshot.

The rule concerns partial-payment eligibility. It derives a quote only
when a linked and authorized vendor has a confirmed partial receipt
covered by the active policy. The amount is received units times unit
price in cents. Separate probes submit that quote to the existing
simulated payment guard, where missing or inexact approval, suspension,
and unknown payment history each leave the ledger empty.

The held-out trial changes invoice, vendor, quantity, and unit price. The
scripted baseline, hand-coded workflow and YAWN read the same synthetic
policy and observations. The report shows cold, published, and retired
outcomes alongside scripted proposal and decision calls. The workflow is
already written to evaluate this policy and executes without per-case edits.
This demonstrates the publication and reuse mechanics offline. The optional
JSON record includes validation and lifecycle events, reviewer provenance,
held-out outcomes, and guard checks.

### Held-out policy revision

```powershell
dotnet run --project src/Yawn.Demo -- learn --policy-change --offline --scripted-approval --record policy-change.json
```

A later policy version requires the warehouse count to corroborate the
receipt. The count is observed under both versions. The prior rule retires
when the new policy takes effect. The replacement proposal receives only
the policy and registered vocabulary, passes separate validation cases,
and stays inactive until the explicit scripted approval. Six independent
fixtures include two invoices that qualified under the old policy but
have missing or contrary warehouse evidence under the new one.

The report includes exact quote accuracy, both rule lifecycles, proposal
and decision counts, and outcomes for the workflow with and without its
one prewritten requirement edit. This edit count concerns the synthetic
workflow and does not measure engineering effort. The trial evaluates
eligibility and quotes with no submission capability.

An optional live mode uses a structured model proposal and one structured
model decision per invoice. It gives both model roles the same policy and
vocabulary. The decision baseline also receives the invoice observations.
This measures policy reuse separately from the multi-turn tool-calling
experiment. The JSON record distinguishes proposal tokens from decision
tokens. Live mode requires an explicit model and total token budget, with
seven generations at most and a 512-token output cap per generation.
The [live policy revision report](docs/governed-policy-live-v1.md) records
the first model run and separates acquisition tokens from replay tokens.

```powershell
dotnet run --project src/Yawn.Demo -- learn --policy-change --live --model MODEL --max-total-tokens 12000 --scripted-approval --record policy-change-live.json
```
