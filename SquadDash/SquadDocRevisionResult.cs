namespace SquadDash;

internal sealed class SquadDocRevisionResult(string text, SquadRuntimeBinding? runtimeBinding) {
    internal string Text {
        get {
            runtimeBinding?.EnsureCurrent();
            return text;
        }
    }
}
