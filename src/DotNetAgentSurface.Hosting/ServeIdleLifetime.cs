using System.Diagnostics;

namespace DotNetAgentSurface.Hosting;

/// <summary>
/// Counts down to an idle stop. The countdown is armed while no request is in flight, restarts on every inbound message and is
/// suspended from the moment a request is accepted until its response is sent.
/// </summary>
internal sealed class ServeIdleLifetime : IDisposable
{
    private readonly TimeSpan _timeout;
    private readonly Action _onIdle;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private int _active;
    private long _dueAt;
    private bool _disposed;

    internal ServeIdleLifetime(TimeSpan timeout, Action onIdle)
    {
        _timeout = timeout;
        _onIdle = onIdle;
        _timer = new Timer(static state => ((ServeIdleLifetime)state!).Expired(), this, Timeout.Infinite, Timeout.Infinite);
    }

    internal bool IsIdle { get; private set; }

    internal void Arm()
    {
        lock (_gate)
        {
            Restart();
        }
    }

    internal void Enter()
    {
        lock (_gate)
        {
            _active++;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    internal void Exit()
    {
        lock (_gate)
        {
            _active = Math.Max(0, _active - 1);
            Restart();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        _timer.Dispose();
    }

    private bool Stopped => _disposed || IsIdle;

    private void Restart()
    {
        if (_disposed)
        {
            return;
        }
        if (_active == 0)
        {
            _dueAt = Stopwatch.GetTimestamp() + (long)(_timeout.TotalSeconds * Stopwatch.Frequency);
            _timer.Change(_timeout, Timeout.InfiniteTimeSpan);
        }
    }

    private void Expired()
    {
        lock (_gate)
        {
            if (Stopped || _active > 0)
            {
                return;
            }

            var remaining = _dueAt - Stopwatch.GetTimestamp();
            if (remaining > 0)
            {
                // Either a stale callback from a superseded countdown, or a timer that fired marginally early.
                _timer.Change(TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency), Timeout.InfiniteTimeSpan);
                return;
            }

            IsIdle = true;
        }

        _onIdle();
    }
}
