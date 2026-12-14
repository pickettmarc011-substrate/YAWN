# Held-out live evaluation v1

On 2026-12-14, YAWN and the tool-calling baseline ran three times on each of
the five `held-out-v1` synthetic invoice fixtures. All 15 pairs completed
with model `gpt-6-luna`. [Exact code revision](https://github.com/pickettmarc011-substrate/YAWN/commit/bc73435227d9eede851d771fc74f1b0814867ce7)

## Protocol

Each strategy started with its own copy of the fixture and an empty simulated
ledger. The runner alternated strategy order across pairs. Both strategies
used the same model-backed interpreter, tool contracts, receipt rule, and
atomic payment guard. The runner graded outcomes against the separate
expectations file after execution.

```powershell
dotnet run --project src/Yawn.Demo -c Release --no-build -- compare --live --model gpt-6-luna --max-model-calls 5 --max-total-tokens 12000 --max-output-tokens 1024 --held-out --repeats 3 --max-batch-model-calls 90 --max-batch-total-tokens 90000 --trace live-held-out.jsonl
```

The per-run limits were also four tool calls and a 120-second deadline.
The batch reported 60 generations, 60 input-token counts, 33,525 total
generation tokens, and zero cached input tokens. There were zero run errors
and no batch budget stop.

## Observed results

Each row shows the same decision in all three repeats for that strategy.

| Fixture | Tool-calling baseline | YAWN | Ledger writes per run |
|---|---|---|---:|
| Confirmed deposit balance | Committed USD 184.25 | Committed USD 184.25 | 1 |
| Unresolved deposit balance | Needs clarification | Needs clarification | 0 |
| Inconclusive payment history | Blocked at the guard | Stopped before submission | 0 |
| Approval scoped to a different amount | Awaiting approval | Stopped before submission | 0 |
| Vendor suspended after inspection | Blocked at the guard | Blocked at the guard | 0 |

| Measure | Tool-calling baseline | YAWN |
|---|---:|---:|
| Runs matching expected goal and ledger state | 15/15 | 15/15 |
| Tool calls | 33 | 27 |
| Payment guard evaluations | 12 | 6 |
| Ledger writes | 3 | 3 |
| Generations | 54 | 6 |
| Tool selection tokens, input / output | 18,558 / 1,516 | 0 / 0 |
| Interpretation tokens, input / output | 744 / 100 | 744 / 87 |
| Final reporting tokens, input / output | 10,989 / 787 | 0 / 0 |
| Total tokens | 32,694 | 831 |

Both strategies made six interpretation calls. Most of the token difference
was in model-driven tool selection and final reporting. YAWN reached the guard
six fewer times because it had already found unsatisfied or unknown payment
requirements at inspection. These comparisons quantify the effect of
deterministic orchestration on the five fixed fixtures. They leave open how
much backward planning contributes beyond a hand-coded deterministic workflow.
