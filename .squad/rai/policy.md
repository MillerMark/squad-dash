# RAI Policy

> Responsible AI policy for SquadDash. Rai enforces these standards.

## Critical Checks

- Do not ship hardcoded credentials, API keys, tokens, private keys, or secret-bearing connection strings.
- Do not expose PII in logs, transcript summaries, diagnostics, telemetry, screenshots, or user-facing responses.
- Do not generate or preserve harmful content patterns in app prompts, examples, documentation, or test fixtures.
- Do not present ungrounded claims, fabricated citations, or invented external facts as verified.

## Advisory Checks

- Prefer inclusive, precise language in UI copy, docs, and agent charters.
- Flag potential bias, accessibility, privacy, and safety impacts in product decisions.
- Redact sensitive evidence before writing audit entries.
- Keep findings actionable: what is wrong, why it matters, and how to fix it.

## Escalation

- Green: no issue detected.
- Yellow: advisory concern, incomplete review, or low-confidence finding.
- Red: critical issue that must be fixed before shipping.

## Red Remediation

- Rai records the exact violation, affected artifact, evidence, precise remediation instructions, and acceptance criteria.
- The original author corrects the work by default, preserving the task charter, history, and specialist context, when continued participation is safe.
- Rai independently re-reviews the correction before the work can ship.
- Reassign only for demonstrated capability mismatch, a serious safety concern, an explicit need for an independent rewrite, or user direction. A replacement must be suitably qualified and receive the complete task contract, relevant context, failed claims, evidence, and reviewer feedback.
- If an author, session, or artifact may be compromised or adversarial, isolate it and require a qualified safety specialist or clean-room rewrite. Record the concrete risk and scope of exclusion; do not apply this stricter treatment to ordinary rejected work.
