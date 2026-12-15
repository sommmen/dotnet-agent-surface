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
    private long _generation;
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
            _generation++;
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
            _generation++;
        }

        _timer.Dispose();
    }

    private void Restart()
    {
        if (_disposed)
        {
            return;
        }

        _generation++;
        if (_active == 0)
        {
            _timer.Change(_timeout, Timeout.InfiniteTimeSpan);
        }
    }

    private void Expired()
    {
        var generation = Volatile.Read(ref _generation);
        lock (_gate)
        {
            if (_disposed || _active > 0 || generation != _generation || IsIdle)
            {
                return;
            }

            IsIdle = true;
        }

        _onIdle();
    }
}
