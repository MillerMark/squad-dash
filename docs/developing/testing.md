# Testing policy

SquadDash tests verify observable behavior and stable contracts, not the textual shape of the implementation.

## Do not test production source text

Tests must not open production `.cs`, `.xaml`, project, or script files and use substring, regular-expression, line-order, or similar text checks to infer that behavior or architecture is correct. These checks are brittle under harmless refactoring and can produce both false failures and false confidence.

Examples of prohibited tests include assertions that:

- a method body contains a particular call or variable name;
- one source statement appears before another;
- `MainWindow.xaml.cs` does or does not contain a state transition;
- a XAML or code-behind file contains an event-handler name as proof that the interaction works.

Instead:

- exercise policy, coordinator, presenter, store, or service APIs with representative state;
- verify returned decisions, state transitions, rendered presentation models, emitted events, and collaborator calls;
- use fakes or recording collaborators to verify ordering and exactly-once behavior;
- extract an internal seam when important behavior is otherwise reachable only through a large UI class;
- use a compiler or a purpose-built static analyzer when enforcing a genuine compile-time architecture rule.

Reading files remains appropriate when the file itself is the product contract: persisted state, migration output, configuration, reports, generated artifacts, fixtures, or other user-visible serialization. The prohibition is against treating implementation source text as the system under test.

Existing source-inspection tests should be migrated to behavioral coverage when touched. New source-inspection tests are not accepted.
