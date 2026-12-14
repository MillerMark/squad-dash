# Run Output — {task title}

> Final assembled artifact from a multi-agent run.

## Termination Condition

**Reason:** {One of: User accepted | Reviewer approved | Constraint budget exhausted | Deadlock — escalated to user | User cancelled}

## Constraint Budgets

<!-- Track all active constraints inline. Remove this section if no constraints are active. -->

| Constraint | Used | Max | Status |
|------------|------|-----|--------|
| Clarifying questions | 📊 {n} | {max} | {Active / Exhausted} |
| Revision cycles | 📊 {n} | {max} | {Active / Exhausted} |

## Result

{Assembled final artifact goes here. This is the Coordinator's synthesis of agent outputs.}

---

## Reviewer Verdict

<!-- Include one block per review. Remove this section if no review occurred. -->

### Review by {Name} ({Role})

| Field | Value |
|-------|-------|
| **Verdict** | {Approved / Rejected} |
| **Failed claims / locations** | {Each missing, failed, or overstated claim and affected artifact location} |
| **Reviewer evidence** | {Observed versus expected behavior and supporting evidence} |
| **Rework instructions** | {Precise correction steps and acceptance criteria} |
| **Correction author** | {Original author by default; if reassigned, name the qualified replacement and documented exception} |
| **Independent verifier** | {Different qualified agent who will verify the correction} |
| **Revision budget** | 📊 {used} / {max} revision cycles remaining |

---

## APPENDIX: RAW AGENT OUTPUTS

<!-- Paste each agent's verbatim response below. Do NOT edit, summarize, rewrite, or wrap in code fences. One section per agent. -->

### {Name} ({Role}) — Raw Output

{Paste agent's verbatim response here, unedited}

### {Name} ({Role}) — Raw Output

{Paste agent's verbatim response here, unedited}
