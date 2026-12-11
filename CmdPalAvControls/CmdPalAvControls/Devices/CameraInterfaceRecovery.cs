using System;
using System.Collections.Generic;

namespace CmdPalAvControls;

internal sealed class CameraInterfaceRecovery
{
    private const int RetryIntervalMilliseconds = 2000;
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private long _nextRetry;

    internal void Track(string[] reenabled, Func<string, bool> isPresent, long now)
    {
        bool hadPending = _pending.Count > 0;
        _pending.UnionWith(reenabled);
        _pending.RemoveWhere(id => !isPresent(id));
        if (!hadPending && _pending.Count > 0)
        {
            _nextRetry = now + RetryIntervalMilliseconds;
        }

    }

    internal bool TakeRetry(long now)
    {
        if (_pending.Count == 0 || now < _nextRetry)
        {
            return false;
        }

        _nextRetry = now + RetryIntervalMilliseconds;
        return true;
    }

    internal void ConfirmVisible(Func<string, bool> isVisible) => _pending.RemoveWhere(id => isVisible(id));
}
