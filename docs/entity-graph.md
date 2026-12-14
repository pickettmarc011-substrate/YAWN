# YAWN entity graph

Follow invoice **INV-1042** from the facts the system starts with to the
payment it can verify. Each box gives the **type in the code** on the first
line and a **concrete example** on the second. The arrows describe how the
objects relate. The last graph uses a separate fixture to show how a policy
rule becomes available to the planner.

## 1. Facts and evidence

Start with one claim about the invoice. The invoice belongs to vendor V-7.
YAWN represents the claim as a `Condition` with two typed arguments. An
`Observation` records what a source said. An `Evaluation` tells the
planner what the current evidence establishes.

```mermaid
flowchart TD
    R["Registry<br/>Invoice review registry"]
    PD["PredicateDefinition<br/>InvoiceVendor(invoice, vendor)"]
    T["TermType<br/>invoice · vendor · usd-cents"]
    C["Condition<br/>InvoiceVendor(INV-1042, V-7)"]
    V["Term<br/>INV-1042 · V-7 · 12500"]
    S["EvidenceStore<br/>Invoice review observations"]
    O["Observation<br/>invoice-link"]
    E["Evaluation<br/>Satisfied · Supported"]

    R -->|registers| PD
    R -->|registers| T
    PD -->|defines the signature of| C
    C -->|has arguments INV-1042 and V-7| V
    V -->|has a declared type| T
    S -->|stores| O
    O -->|records evidence about| C
    E -->|evaluates at a given time| C
    E -->|lists the current evidence ID| O
```

`INV-1042:invoice`, `V-7:vendor`, and `12500:usd-cents` are concrete
terms. The amount is $125.00 and appears in other conditions such as
`PaymentApproved(INV-1042, V-7, 12500)`. Each observation carries a
source and timestamp. A positive authorization can become `Unknown`
when it expires. A current suspension yields `Unsatisfied`.

## 2. Plan, approval, and payment

This view follows the receipt route from the `--require-approval` demo.
The planning result contains candidate graphs. Each graph identifies
its steps and their dependencies. The approval request, guard checks,
and ledger entry come from execution.

```mermaid
flowchart TD
    G["Condition used as the goal<br/>Paid(INV-1042)"]
    P["PlanningResult<br/>Receipt and ledger candidates for INV-1042"]
    C["PlanCandidate<br/>Receipt route · root node 7"]
    R["RuleDefinition<br/>receipt-review@1"]
    N["PlanNode<br/>7 · proposed payment for INV-1042"]
    A["CapabilityContract<br/>simulate-payment@1 · Act"]
    Q["ApprovalRequest<br/>approval-request-1"]
    V["Observation<br/>approval-request-1-decision"]
    H["PaymentCheck<br/>PaymentApproved(INV-1042, V-7, 12500)"]
    P2["PaymentResult<br/>Committed"]
    E["PaymentEntry<br/>demo-payment-1 · $125.00"]
    O["Observation<br/>simulated-ledger-payment"]

    P -->|contains| C
    C -->|has root| N
    C -->|uses for its review prerequisite| R
    N -->|targets| G
    N -->|names the versioned action| A
    Q -->|approved decision supplies| V
    V -->|supports| H
    A -->|requires the condition checked by| H
    P2 -->|records| H
    P2 -->|includes the committed entry| E
    E -->|is the source of| O
    O -->|supports| G
```

On the first attempt, approval evidence is missing and the result is
`AwaitingApproval`. The scripted reviewer approves the request. When the
guard runs again, it checks that approval and the other requirements.
The committed ledger entry supplies the evidence for `Paid(INV-1042)`.
The plan records the proposed steps. The ledger entry records the result
of a successful execution.

The receipt rule has a premise, represented as an `Expression` joining
the invoice-to-vendor link, authorization, and receipt match. The plan
node's `Bindings` associate rule or tool parameters with concrete terms
such as `invoice = INV-1042` and `vendor = V-7`.

The same `CapabilityContract` type also covers a vendor-register
lookup (`check-vendor-register@1`), a ledger comparison
(`compare-ledger@1`), and a composite review (`review-receipt@1`).
[How the planner builds the candidate graph](planner.md)

## 3. How a rule joins the planner

The policy-change trial adds an independent warehouse count to the
requirements for a partial-payment quote. The proposal names the policy
version and digest it relies on. A reviewer approves the exact proposal
digest after validation.

```mermaid
flowchart TD
    P["PartialPaymentPolicy<br/>partial-receipt-policy@3"]
    Q["PartialRuleProposal<br/>confirmed-partial-receipt@3"]
    V["ValidationCheck<br/>validate-warehouse-disagrees · passed"]
    A["RuleApproval<br/>scripted-demo-reviewer · ScriptedDemo"]
    L["PartialRulePublication<br/>Published"]
    R["RuleDefinition<br/>confirmed-partial-receipt@3"]
    C["Condition<br/>PartialPaymentEligible(revision-1, V-108, 4 units)"]

    Q -->|cites| P
    L -->|tracks| Q
    L -->|records| V
    L -->|requires and records| A
    A -->|approves the exact proposal digest| Q
    L -->|makes available for planning| R
    R -->|can derive eligibility for| C
```

Here the approval concerns **publishing a rule**. In the payment graph,
the approval concerns **one invoice, vendor, and amount**. In the
policy-change trial, publishing the replacement allows the planner to use
it when evaluating eligibility. That trial ends with a quote, before any
payment submission. [Live policy-revision trial](governed-policy-live-v1.md)

## See the examples in the demo

From the repository root with the .NET 10 SDK, run any of these offline demos.

```sh
dotnet run --project src/Yawn.Demo -- demo --offline
dotnet run --project src/Yawn.Demo -- pay --offline --require-approval
dotnet run --project src/Yawn.Demo -- learn --policy-change --offline --scripted-approval
```
