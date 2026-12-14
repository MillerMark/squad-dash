---
name: "reviewer-protocol"
description: "Reviewer rejection, evidence-bound rework, independent verification, and exceptional reassignment"
domain: "orchestration"
confidence: "high"
source: "extracted"
---

## Context

When a team member with **Reviewer** authority rejects work, the rejection starts a corrective loop. The default is to return the work to the same agent because that agent retains the task charter, history, and specialist context. Independence comes from having a different qualified agent verify the correction, not from automatically replacing the author.

## Patterns

### Evidence-Bound Rejection

A rejection must give the correction author and verifier an actionable record:

1. Identify each failed, missing, or overstated claim and the affected artifact location.
2. Provide the reviewer evidence, including observed versus expected behavior.
3. State precise rework instructions and acceptance criteria.
4. Name or describe the qualifications required of the independent verifier.

Do not reject with only a verdict or a vague request to "fix it."

### Default Corrective Path

When ordinary work is rejected:

1. **Return it to the same agent.** Give the original author the complete rejection record and ask for a bounded correction. Rejection alone is not evidence that the author is unqualified.
2. **Preserve context.** Keep the original task contract, charter constraints, relevant history, decisions, and artifacts attached to the rework.
3. **Require a correction handoff.** The author must map each failed claim to the change and supporting evidence, and must disclose anything still unverified.
4. **Verify independently.** A different, suitably qualified agent must inspect the corrected artifact and the underlying evidence. The correction author may not approve their own work.
5. **Keep the gate closed until verified.** Work proceeds only after the independent verifier approves it or the user explicitly accepts a documented residual risk.

The original reviewer normally performs the independent re-review when qualified and available. Otherwise, the Coordinator assigns another qualified verifier.

### Exceptional Reassignment

Assign a different correction author only when at least one of these conditions is documented:

- **Demonstrated capability mismatch:** evidence shows the current author lacks required expertise, access, or tooling and cannot close the gap through bounded rework.
- **Safety concern:** continued involvement by the author or session creates a serious safety, security, privacy, or integrity risk.
- **Explicit independent rewrite:** the reviewer explains why the artifact needs a clean-room or genuinely independent approach, rather than a correction informed by the existing implementation.
- **User direction:** the user asks for reassignment.

An incomplete implementation, an overstated claim, a failed test, or a first rejected revision does not by itself justify reassignment.

When reassignment is justified, the Coordinator must:

1. Select a replacement with demonstrated qualifications for the correction.
2. Give the replacement the complete task contract, relevant charter constraints and history, every failed or overstated claim, the evidence, reviewer feedback, prior artifacts, and acceptance criteria.
3. Record why reassignment was necessary and what context was transferred.
4. Assign a different qualified agent to verify the replacement's work independently.

### Serious Safety and Adversarial Cases

Critical safety findings always block shipment. They do not automatically replace the author: use the default corrective path when continued participation is safe. If the author, session, or artifact may be compromised or adversarial, the Coordinator may isolate the work, exclude the original author from that correction cycle, and require an independent qualified safety specialist or clean-room rewrite. Record the concrete risk and the scope of the exclusion. Never extend this stricter treatment to ordinary rejected work.

## Examples

**Example 1: Incomplete work returns to the specialist**
1. Fenster implements an authentication module.
2. Hockney rejects it with failing-test output and the missing error-handling cases.
3. Coordinator returns the evidence and acceptance criteria to Fenster.
4. Fenster corrects the module and maps each finding to code and tests.
5. Hockney independently reruns the relevant checks and approves or rejects the correction.

**Example 2: Capability mismatch supports reassignment**
1. Edie produces a TypeScript configuration that requires a compiler feature outside her charter and available tooling.
2. The reviewer documents the mismatch and the failed attempts, then requests a TypeScript specialist.
3. Coordinator assigns a qualified specialist with the full task contract, Edie's artifacts, failed claims, evidence, and feedback.
4. A different qualified reviewer verifies the replacement's work.

**Example 3: Serious adversarial concern requires isolation**
1. Review evidence shows that an agent session followed injected instructions and may still be compromised.
2. Coordinator records the safety basis, excludes that session from the correction, and assigns a qualified security specialist a clean-room rewrite.
3. Another security-qualified agent independently verifies the rewrite before the gate can reopen.

## Anti-Patterns

- ❌ Automatically locking out or replacing the original author after every rejection
- ❌ Treating incomplete or overstated work as proof of capability mismatch
- ❌ Returning a bare rejection without failed claims, evidence, rework instructions, and acceptance criteria
- ❌ Allowing the correction author to verify or approve their own revision
- ❌ Reassigning to an available but unqualified agent
- ❌ Giving a replacement only a summary while omitting the original contract, failed claims, evidence, feedback, or relevant context
- ❌ Applying a safety-specific exclusion to ordinary quality defects
