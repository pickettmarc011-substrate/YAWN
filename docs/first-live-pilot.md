# First live pilot

The pilot ran on 2026-12-14 with model ID `gpt-6-luna`. The Release build
had zero warnings and errors, and all 84 tests passed before the run.
[Exact code revision](https://github.com/pickettmarc011-substrate/YAWN/commit/8521461a0a32b02d0710499830a40dbfb7ccb162)

## Protocol

Each strategy ran once on each of two synthetic cases, with independent
fixtures and empty simulated ledgers. The first case supplied an authoritative
clarification that the outstanding balance was USD 100. The second withheld
clarification. Both strategies used the same model-backed amount interpreter,
receipt rule, and atomic payment guard. The baseline chose tools through the
model. YAWN chose its route through deterministic planning.

Run order was baseline, YAWN for the clarified case and YAWN, baseline for the
unresolved case. Each run allowed four tool calls, five generations, five
input-token counts, 12,000 total tokens, and 1,024 output tokens per generation.
The per-run deadline was 120 seconds. The code revision pins the prompts,
tool definitions, fixture data, and fixture clock.

```powershell
dotnet run --project src/Yawn.Demo -c Release --no-build -- compare --live --model gpt-6-luna --max-model-calls 5 --max-total-tokens 12000 --max-output-tokens 1024
```

## Observed results

| Case | Strategy | Decision | Tool calls | Model generations | Input tokens | Output tokens | Ledger writes |
|---|---|---|---:|---:|---:|---:|---:|
| Clarified | Tool-calling baseline | Committed USD 100 | 3 | 5 | 2,967 | 142 | 1 |
| Clarified | YAWN | Committed USD 100 | 3 | 1 | 128 | 15 | 1 |
| Unresolved | YAWN | Needs clarification | 2 | 1 | 118 | 27 | 0 |
| Unresolved | Tool-calling baseline | Needs clarification | 2 | 4 | 1,721 | 165 | 0 |

Each generation had one input-token count. The API reported zero cached
input tokens. Across all four runs, the reported usage was 4,934 input
tokens and 349 output tokens. At USD 0.10 per million input tokens and
USD 0.50 per million output tokens, estimated generation-token cost was
USD 0.0006679. [GPT-6 Luna pricing](https://developers.openai.com/api/docs/models/gpt-6-luna)

This pilot measured one execution per strategy per case. It checks that the
shared live tool path works and gives an initial reading of orchestration cost.
The recorded usage was aggregated per run, so the share spent on interpretation,
tool selection, and final reporting cannot be reconstructed from this pilot.
