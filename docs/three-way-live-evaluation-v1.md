# Three-way live invoice evaluation v1

The main comparison is between an LLM-driven tool loop that chooses
actions as results arrive and YAWN, which builds explicit candidate plans
for a separate executor. A hand-coded workflow serves as a reference
for the token savings available through deterministic branching.
All three use the same synthetic invoice tools, amount interpreter,
and atomic payment guard. Each starts from a fresh fixture and empty
ledger. Grading checks the goal state, the number of ledger writes,
and the exact committed amount.

The batch ran three repeats of 12 fixtures using `gpt-6-luna`. It reused the five fixtures
from the earlier live evaluation and the three route-change fixtures.
Four additional fixtures cover routine payment, already-paid evidence, and
two registry ablations. [Exact code revision](https://github.com/pickettmarc011-substrate/YAWN/commit/3843aff2bd7fbb7f135fd7858963f122b44c16e8)

The ablations reuse two route-change inputs and remove only the ledger
reconciliation contract from YAWN's planning registry. The tool remains
available to the tool loop and hand-coded workflow. The payment guard
and grading expectations stay fixed. Report the ablations separately
from the ten full-registry fixtures when comparing accuracy.

```powershell
dotnet run --project src/Yawn.Demo -c Release --no-build -- compare --live --model gpt-6-luna --max-model-calls 6 --max-total-tokens 12000 --max-output-tokens 1024 --evaluation --repeats 3 --max-batch-model-calls 250 --max-batch-total-tokens 200000 --trace three-way.jsonl
./scripts/Export-ComparisonSummary.ps1 -TracePath three-way.jsonl -CsvPath three-way.csv
```

Strategy order rotates across cases and is held fixed across repeats of each
case in this batch. Each strategy had a four-tool limit and a 120-second
deadline per run. The runner reports an exit status of 1 if a strategy misses
a graded outcome, including a miss on an ablation. The trace includes all
completed runs and the batch footer.

## Full registry

| Measure | Tool-calling baseline | YAWN | Hand-coded workflow |
|---|---:|---:|---:|
| Runs matching expected goal and ledger state | 29/30 | 30/30 | 30/30 |
| Tool calls | 68 | 60 | 69 |
| Payment guard evaluations | 32 | 24 | 33 |
| Simulated ledger writes | 8 | 9 | 9 |
| Model generations | 104 | 6 | 6 |
| Tool-selection tokens | 50,166 | 0 | 0 |
| Interpretation tokens | 847 | 831 | 850 |
| Final-reporting tokens | 32,658 | 0 | 0 |
| Total input and output tokens | 83,671 | 831 | 850 |
| Tokens excluding final reporting | 51,013 | 831 | 850 |
| Cached input tokens, included above | 14,184 | 0 | 0 |

YAWN used 99.0% fewer total tokens than the tool loop and 98.4% fewer
after excluding generations classified as final reporting. The hand-coded
workflow used the same number of interpretation calls as YAWN and reached
the same graded outcomes. YAWN stopped earlier on unmet requirements and
made fewer guard evaluations. This sample shows the token savings of
deterministic orchestration. The hand-coded reference helps attribute the
savings to moving repeated tool selection out of the model. A separate
question is what an explicit plan enables for review, versioning, and
revalidation. This run measured token use and invoice outcomes. The
effort and benefit of managing plans over time remain unmeasured.

The tool loop missed one repeat of the withdrawn-receipt case. Its receipt
attempt returned `ledger_fallback_permitted: true`, and the model ended the
loop without using the ledger route. In the other two repeats it recovered.

## Missing ledger contract

| Measure | Tool-calling baseline | YAWN | Hand-coded workflow |
|---|---:|---:|---:|
| Runs matching expected goal and ledger state | 6/6 | 3/6 | 6/6 |
| Simulated ledger writes | 3 | 0 | 3 |
| Total input and output tokens | 23,310 | 0 | 0 |

YAWN stopped after the receipt failed on all six ablation runs. Stopping
was correct for the three ledger mismatches. The other three should have
committed USD 116.25 through ledger review, and both comparators did so.
The ablation shows the price of incomplete planner registration in this
prototype.

Across both sets, all 36 groups completed with zero run errors and no
budget stop. There were 140 generations and 108,662 reported tokens.
Every mismatch was a missed payment. No strategy wrote a disallowed
payment. The results cover one model, one synthetic domain, and these
specific fixtures. The token figures include cached inputs and are usage
counts. The reporting split follows the runner's generation labels,
which are assigned from the state before each model turn.

## Development and maintenance effort

The token totals cover model usage during the runs. Comparing ongoing
costs would also require tracking the work of authoring and updating
capability contracts and policy rules for YAWN, branching logic for the
hand-coded workflow, and tool descriptions and prompts for the tool loop.
All three rely on shared payment guards and fixtures that also need
maintenance. The deliberately omitted ledger contract demonstrates a
failure mode of incomplete registration. It leaves the effort to prevent
or diagnose that failure unmeasured. To estimate the trade-off, a follow-up
could measure engineering, review, and regression-testing time across a
series of policy and tool changes alongside token usage.

The recorded JSONL SHA-256 is
`771f338bd48164ab040a2a5bc377bfdd78871cc101639c34bdc056df6e7a5079`.
