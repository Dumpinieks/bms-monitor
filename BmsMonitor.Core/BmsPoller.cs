using System.Threading.Channels;
using BmsMonitor.Ble;
using BmsMonitor.Net;
using BmsMonitor.Protocols;

namespace BmsMonitor;

public sealed record PollerOptions(ConnectOptions Connect)
{
    public int Threshold { get; init; } = 25;
    public int Hysteresis { get; init; } = 5;
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan OfflineAlert { get; init; } = TimeSpan.Zero;
    public TimeSpan EstimateWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When set, a failed Bluetooth read falls back to this instance's LAN peers - the BMS
    /// accepts a single connection, so another machine may be holding it.
    /// </summary>
    public PeerFinder? Peers { get; init; }

    /// <summary>
    /// Hard ceiling on one read from an open session. The Bluetooth stacks can stop answering
    /// without ever failing - a BlueZ D-Bus call has no timeout of its own and its proxy takes
    /// no cancellation token - which would otherwise wedge the loop silently and forever.
    /// </summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Same ceiling for a whole connect. Generous, because on Linux a connect legitimately
    /// includes a discovery window plus retries.
    /// </summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMinutes(3);
}

public sealed record BmsReading(BmsStatus Status, BatteryState State, TimeSpan? TimeLeft, DateTime Time)
{
    /// <summary>Battery power in watts; negative while discharging, like the current.</summary>
    public double? PowerW => Status.VoltageV * Status.CurrentA;

    /// <summary>Bluetooth address of the BMS this was read from, when known.</summary>
    public string? Address { get; init; }

    /// <summary>Protocol it was read with ("Daly", "JBD").</summary>
    public string? Protocol { get; init; }

    /// <summary>
    /// Set when the reading came from a LAN peer rather than our own Bluetooth link; the
    /// address and protocol above are then the peer's, not ours.
    /// </summary>
    public string? PeerName { get; init; }
}

/// <summary>
/// Polls the BMS, reconnecting as needed, and raises Windows notifications when the battery gets low.
/// Without a configured address it searches once; after that it sticks to the BMS it found, so another
/// BMS nearby is never picked up while ours is temporarily unreachable.
/// Events are raised on a thread-pool thread.
/// </summary>
public sealed class BmsPoller(PollerOptions options, Action<string> log)
{
    public event Action<BmsReading>? ReadingReceived;
    public event Action<string>? Failed;
    /// <summary>Raised with the BMS address after each (re)connection.</summary>
    public event Action<ulong>? Connected;

    /// <summary>Protocol of the live session ("Daly", "JBD"), or null while disconnected.</summary>
    public string? ProtocolName { get; private set; }

    sealed record PendingCommand(Func<BmsSession, CancellationToken, Task> Run, TaskCompletionSource Done);

    // Commands run inside the loop, on its session: the BMS accepts a single connection, and
    // two exchanges interleaved on one channel would read each other's replies.
    readonly Channel<PendingCommand> _commands = Channel.CreateUnbounded<PendingCommand>();

    /// <summary>
    /// Sets the charge level the BMS reports, between polls; a fresh reading follows straight
    /// after. Fails with <see cref="BmsPasswordException"/> on a wrong password, and with
    /// <see cref="IOException"/> while the BMS is not connected here (e.g. readings are
    /// borrowed from a LAN peer).
    /// </summary>
    public Task SetSocAsync(double percent, string password, CancellationToken ct = default)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.Writer.TryWrite(new PendingCommand((session, token) => session.SetSocAsync(percent, password, token), done));
        return done.Task.WaitAsync(ct);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var o = options;
        var estimator = new RuntimeEstimator(o.EstimateWindow);
        ulong? address = o.Connect.Address;
        BmsSession? session = null;
        var armed = true;
        var lastSuccess = DateTime.Now;
        var offlineNotified = false;
        try
        {
            while (true)
            {
                try
                {
                    if (session is { IsConnected: false })
                    {
                        session.Dispose();
                        session = null;
                    }

                    BmsStatus status;
                    if (session is null)
                    {
                        (session, status, var connected) = await ConnectWithTimeoutAsync(o, address, ct);
                        address = connected;
                        ProtocolName = session.Protocol.Name;
                        log($"Connected to {BleAddress.Format(connected)} ({session.Protocol.Name} protocol).");
                        Connected?.Invoke(connected);
                    }
                    else
                    {
                        // WaitAsync abandons the wait rather than cancelling the call, which is
                        // the only lever available: the stack may never answer. The session is
                        // disposed in the catch below, and disposal is itself bounded.
                        status = await session.ReadStatusAsync(ct).WaitAsync(o.ReadTimeout, ct);
                    }

                    var now = DateTime.Now;
                    lastSuccess = now;
                    offlineNotified = false;
                    var (state, timeLeft) = estimator.Update(status, now);
                    Publish(new BmsReading(status, state, timeLeft, now)
                    {
                        Address = address is { } found ? BleAddress.Format(found) : null,
                        Protocol = ProtocolName,
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log($"Read failed: {ex.Message}");
                    session?.Dispose();
                    session = null;
                    ProtocolName = null;

                    // The BMS answers one client at a time, so the likeliest reason we cannot
                    // read it is that another machine already has it. Ask the LAN before
                    // declaring the battery offline.
                    var shared = o.Peers is null ? null : await FromPeerAsync(o.Peers, ct);
                    if (shared is not null)
                    {
                        lastSuccess = DateTime.Now;
                        offlineNotified = false;
                        Publish(shared);
                        await WaitAsync(ct);
                        continue;
                    }

                    Failed?.Invoke(ex.Message);
                    if (o.OfflineAlert > TimeSpan.Zero && !offlineNotified && DateTime.Now - lastSuccess > o.OfflineAlert)
                    {
                        Notifier.Show("BMS unreachable", $"No data from the BMS since {lastSuccess:HH:mm}.");
                        offlineNotified = true;
                    }
                }

                await WaitAsync(ct);
            }
        }
        finally
        {
            session?.Dispose();
            while (_commands.Reader.TryRead(out var abandoned))
                abandoned.Done.TrySetCanceled(ct);
        }

        // Sleeps until the next poll, running any command that comes in meanwhile; after one,
        // it returns at once so the next reading shows its effect.
        async Task WaitAsync(CancellationToken token)
        {
            PendingCommand? command;
            using (var interval = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                interval.CancelAfter(o.Interval);
                try
                {
                    command = await _commands.Reader.ReadAsync(interval.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return;
                }
            }

            if (session is null)
            {
                command.Done.TrySetException(new IOException(o.Peers is null
                    ? "The BMS is not connected."
                    : "The BMS is not connected here; readings may be coming from another machine, which holds its connection."));
                return;
            }
            try
            {
                await command.Run(session, token).WaitAsync(o.ReadTimeout, token);
                command.Done.TrySetResult();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                command.Done.TrySetCanceled(token);
                throw;
            }
            catch (Exception ex)
            {
                log($"Command failed: {ex.Message}");
                command.Done.TrySetException(ex);
                // A refused password or an unsupported command says nothing about the link;
                // anything else may have left the channel mid-exchange, so start afresh.
                if (ex is not (BmsPasswordException or NotSupportedException or ArgumentException))
                {
                    session.Dispose();
                    session = null;
                    ProtocolName = null;
                }
            }
        }

        async Task<(BmsSession Session, BmsStatus Status, ulong Address)> ConnectWithTimeoutAsync(
            PollerOptions settings, ulong? known, CancellationToken token)
        {
            var connect = BmsConnector.ConnectAsync(settings.Connect, known, log, token);
            try
            {
                return await connect.WaitAsync(settings.ConnectTimeout, token);
            }
            // Only WaitAsync's own timeout: the connect itself also fails with TimeoutException
            // when the BMS does not answer, and that one is over, not abandoned.
            catch (TimeoutException) when (!connect.IsFaulted)
            {
                log($"Connect gave up after {settings.ConnectTimeout.TotalSeconds:0} s; retrying.");
                // Abandoned, not stopped. Should it still succeed, nothing else would ever
                // dispose it and the BMS's one connection would stay held for good.
                _ = connect.ContinueWith(
                    finished =>
                    {
                        if (finished.IsCompletedSuccessfully)
                            finished.Result.Session.Dispose();
                        else
                            _ = finished.Exception; // observe, so it is not raised as unhandled
                    },
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                throw;
            }
        }

        // Raises the reading and handles the low-battery alert, whatever the reading's source:
        // it is the same battery either way.
        void Publish(BmsReading reading)
        {
            ReadingReceived?.Invoke(reading);

            var soc = reading.Status.SocPercent;
            if (armed && soc <= o.Threshold)
            {
                var details = string.Join(", ", new[]
                {
                    reading.Status.VoltageV is { } v ? $"{v:0.00} V" : null,
                    reading.State == BatteryState.Discharging && reading.TimeLeft is { } t ? $"~{Format.Duration(t)} left" : null,
                    reading.PeerName is { } peer ? $"via {peer}" : null,
                }.OfType<string>());
                Notifier.Show("BMS battery low",
                    $"Battery is at {soc:0.#}%" + (details.Length > 0 ? $" ({details})" : ""));
                log("Low battery notification sent.");
                armed = false;
            }
            else if (!armed && soc >= o.Threshold + o.Hysteresis)
            {
                armed = true;
            }
        }

        async Task<BmsReading?> FromPeerAsync(PeerFinder peers, CancellationToken token)
        {
            try
            {
                if (await peers.TryFetchAsync(token) is not { } hit)
                    return null;
                if (hit.Snapshot.ToReading() is not { } reading)
                    return null;
                var name = hit.Peer.Name.Length > 0 ? hit.Peer.Name : hit.Peer.Address.ToString();
                log($"Using readings shared by {hit.Peer}.");
                return reading with { PeerName = name };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"Peer lookup failed: {ex.Message}");
                return null;
            }
        }
    }
}

public static class Format
{
    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 100 ? $"{t.TotalDays:0} d"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m"
        : $"{Math.Max(1, (int)t.TotalMinutes)} min";

    public static string Power(double watts) => Math.Abs(watts) >= 1000 ? $"{watts / 1000:0.00} kW" : $"{watts:0} W";
}
