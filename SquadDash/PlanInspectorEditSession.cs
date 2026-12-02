using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadDash;

internal enum PlanInspectorExitChoice
{
    Save,
    Discard,
    Cancel,
}

internal sealed class PlanInspectorEditSession
{
    private readonly Func<IEnumerable<string?>> _readValues;
    private string?[] _originalValues;

    public PlanInspectorEditSession(Func<IEnumerable<string?>> readValues)
    {
        _readValues = readValues;
        _originalValues = readValues().ToArray();
    }

    public bool IsDirty => !_originalValues.SequenceEqual(_readValues(), StringComparer.Ordinal);

    public void AcceptChanges() => _originalValues = _readValues().ToArray();

    public bool TryLeave(Func<PlanInspectorExitChoice> confirm, Func<string?> save, out string? error)
    {
        error = null;
        if (!IsDirty)
            return true;

        switch (confirm())
        {
            case PlanInspectorExitChoice.Save:
                error = save();
                return error is null;
            case PlanInspectorExitChoice.Discard:
                return true;
            default:
                return false;
        }
    }
}
