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
    private Func<string?>? _discardGateCreation;

    public PlanInspectorEditSession(Func<IEnumerable<string?>> readValues)
    {
        _readValues = readValues;
        _originalValues = readValues().ToArray();
    }

    public bool IsDirty => !_originalValues.SequenceEqual(_readValues(), StringComparer.Ordinal);

    public string? FreshGateId { get; private set; }

    public void TrackGateCreation(string gateId, Func<string?> discardCreation)
    {
        FreshGateId = gateId;
        _discardGateCreation = discardCreation;
    }

    private void AcceptGateCreation()
    {
        FreshGateId = null;
        _discardGateCreation = null;
    }

    public void AcceptChanges()
    {
        _originalValues = _readValues().ToArray();
        AcceptGateCreation();
    }

    public bool TryDiscard(out string? error)
    {
        error = _discardGateCreation?.Invoke();
        if (error is not null)
            return false;
        AcceptGateCreation();
        return true;
    }

    public bool TryLeave(Func<PlanInspectorExitChoice> confirm, Func<string?> save, out string? error)
    {
        error = null;
        if (!IsDirty)
        {
            AcceptGateCreation();
            return true;
        }

        switch (confirm())
        {
            case PlanInspectorExitChoice.Save:
                error = save();
                if (error is null)
                    AcceptGateCreation();
                return error is null;
            case PlanInspectorExitChoice.Discard:
                return TryDiscard(out error);
            default:
                return false;
        }
    }
}
