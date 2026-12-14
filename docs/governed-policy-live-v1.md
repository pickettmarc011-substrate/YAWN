# Governed policy revision, live evaluation v1

The synthetic partial-payment policy added an independent warehouse count
as a prerequisite. The old rule retired. The proposal model received the
revised policy text and registered vocabulary. The direct model baseline
received those same inputs plus the observations for each invoice.
Validation and replay used separate fixtures.

The run used `gpt-6-luna`, a 12,000-token total cap, up to seven
generations, and a 512-token output cap per generation.
[Exact code revision](https://github.com/pickettmarc011-substrate/YAWN/commit/fb0b63aabe73b0e591a8bbefe980260bca12c695)

```powershell
dotnet run --project src/Yawn.Demo -c Release --no-build -- learn --policy-change --live --model gpt-6-luna --max-total-tokens 12000 --scripted-approval --record policy-change-live.json
```

| Strategy or phase | Correct held-out outcomes | Generations | Input tokens | Output tokens |
|---|---:|---:|---:|---:|
| YAWN replacement proposal | — | 1 | 222 | 63 |
| YAWN replay with the published rule | 6/6 | 0 | 0 | 0 |
| Direct model baseline | 6/6 | 6 | 2,871 | 295 |
| Hand-coded workflow, original | 4/6 | 0 | 0 | 0 |
| Hand-coded workflow, with warehouse requirement added | 6/6 | 0 | 0 | 0 |

The replacement passed all 11 validation cases. After scripted approval,
YAWN quoted USD 36.00 and USD 37.40 for the two eligible invoices and
withheld a quote for the other four. The previous rule had quoted two of
those four because it required no warehouse corroboration. The unchanged
workflow made the same two errors under the revised policy. No cached
input tokens were reported.

The measured acquisition cost was 285 generation tokens. Validation ran
locally. Approval was scripted, so human review time and publication effort
are unmeasured. The hand-coded change was one prewritten requirement.
This single acquisition run measures eligibility and quoting in a fixed
vocabulary. The baseline was a direct model decision per invoice. The
separate three-way evaluation uses a multi-turn tool loop.

The recorded JSON SHA-256 is
`c34d63ca77bdf0f0d722ebcd79ef1528cd68397b4a5094101a138e3c4f92fb74`.
