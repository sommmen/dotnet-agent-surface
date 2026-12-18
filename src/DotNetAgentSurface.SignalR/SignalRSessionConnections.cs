using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace DotNetAgentSurface.SignalR;

/// <summary>One connection for the duration of a call: closed afterwards, or handed back to its session slot.</summary>
internal sealed class Lease(HubConnection connection, List<IDisposable> handlers, SessionConnections.Slot? slot)
{
    internal HubConnection Connection { get; } = connection;

    internal void Discard(Exception? exception)
    {
        if (slot is not null && exception is not HubException)
        {
            slot.Broken = true;
        }
    }

    internal async Task ReleaseAsync()
    {
        foreach (var handler in handlers)
        {
            handler.Dispose();
        }

        if (slot is null)
        {
            await SignalRClientRunner.CloseAsync(Connection).ConfigureAwait(false);
            return;
        }

        await slot.ReleaseAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// The connections one resident session keeps open, one slot per registered hub. A slot is replaced when its connection is no
/// longer connected, when a call fails mid-flight, or when the endpoint or credential identity changes, and every slot is closed
/// when the session ends. Calls use a slot one at a time.
/// </summary>
internal sealed class SessionConnections : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SignalRClientHubOptions, Slot> _slots = [];
    private bool _disposed;

    internal async Task<Lease> LeaseAsync(
        SignalRClientHubOptions hub,
        Uri url,
        string? credential,
        Func<HubConnection, List<IDisposable>> attachHandlers,
        Func<Task<(HubConnection Connection, List<IDisposable> Handlers)>> connect,
        CancellationToken cancellationToken)
    {
        var slot = GetSlot(hub);
        await slot.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var identity = $"{url.AbsoluteUri}|{Fingerprint(credential)}";
            if (slot.Connection is { } current && (slot.Broken || slot.Identity != identity || current.State != HubConnectionState.Connected))
            {
                await slot.ResetAsync().ConfigureAwait(false);
            }

            if (slot.Connection is null)
            {
                var (connection, handlers) = await connect().ConfigureAwait(false);
                slot.Connection = connection;
                slot.Identity = identity;
                return new Lease(connection, handlers, slot);
            }

            return new Lease(slot.Connection, attachHandlers(slot.Connection), slot);
        }
        catch
        {
            await slot.ReleaseAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Slot[] slots;
        lock (_gate)
        {
            _disposed = true;
            slots = [.. _slots.Values];
            _slots.Clear();
        }

        foreach (var slot in slots)
        {
            await slot.CloseAsync().ConfigureAwait(false);
        }
    }

    private Slot GetSlot(SignalRClientHubOptions hub)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(hub, out var slot))
            {
                slot = new Slot();
                _slots[hub] = slot;
            }

            return slot;
        }
    }

    private static string Fingerprint(string? credential) =>
        string.IsNullOrEmpty(credential) ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));

    internal sealed class Slot
    {
        private readonly SemaphoreSlim _use = new(1, 1);

        internal HubConnection? Connection { get; set; }

        internal string? Identity { get; set; }

        internal bool Broken { get; set; }

        internal Task EnterAsync(CancellationToken cancellationToken) => _use.WaitAsync(cancellationToken);

        internal async Task ReleaseAsync()
        {
            if (Broken)
            {
                await ResetAsync().ConfigureAwait(false);
            }

            _use.Release();
        }

        internal async Task CloseAsync()
        {
            await _use.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await ResetAsync().ConfigureAwait(false);
        }

        internal async Task ResetAsync()
        {
            var connection = Connection;
            Connection = null;
            Identity = null;
            Broken = false;
            if (connection is not null)
            {
                await SignalRClientRunner.CloseAsync(connection).ConfigureAwait(false);
            }
        }
    }
}
