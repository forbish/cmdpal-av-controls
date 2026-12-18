using System;
using System.Collections.Generic;

namespace CmdPalAvControls;

internal sealed class CameraInterfaceRecovery
{
    private const int FastRetryStepMs = 50;
    private const int SlowRetryMs = 2000;
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private long _nextRetry;
    private int _retryDelay;

    internal bool Pending => _pending.Count != 0;

    internal long NextRetry => Pending ? _nextRetry : long.MaxValue;

    internal bool FastRetryPending => _retryDelay < SlowRetryMs;

    internal void Track(string[] reenabled, Func<string, bool> isPresent, long now)
    {
        _pending.RemoveWhere(id => !isPresent(id));
        foreach (var id in reenabled)
        {
            if (isPresent(id) && _pending.Add(id))
            {
                _retryDelay = FastRetryStepMs;
                _nextRetry = now + _retryDelay;
            }
        }
    }

    internal bool TakeRetry(long now)
    {
        if (now < NextRetry)
        {
            return false;
        }

        _retryDelay = _retryDelay < 4 * FastRetryStepMs ? _retryDelay + FastRetryStepMs : SlowRetryMs;
        _nextRetry = now + _retryDelay;
        return true;
    }

    internal void ConfirmReady(Func<string, bool> isReady) => _pending.RemoveWhere(id => isReady(id));
}
