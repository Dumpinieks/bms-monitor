using BmsMonitor.Ble;

namespace BmsMonitor.Protocols;

public sealed record BmsStatus(
    double SocPercent,
    double? VoltageV = null,
    double? CurrentA = null,
    double? RemainingAh = null,
    double? NominalAh = null,
    int? Cycles = null,
    IReadOnlyList<double>? TemperaturesC = null)
{
    public override string ToString()
    {
        var parts = new List<string> { $"SOC {SocPercent:0.#}%" };
        if (VoltageV is { } v) parts.Add($"{v:0.00} V");
        if (CurrentA is { } a) parts.Add($"{a:+0.00;-0.00;0.00} A");
        if (RemainingAh is { } r) parts.Add(NominalAh is { } n ? $"{r:0.00}/{n:0.00} Ah" : $"{r:0.00} Ah");
        if (Cycles is { } c) parts.Add($"{c} cycles");
        if (TemperaturesC is { Count: > 0 } t) parts.Add(string.Join("/", t.Select(x => $"{x:0.#}")) + " °C");
        return string.Join(", ", parts);
    }
}

public interface IBmsProtocol
{
    string Name { get; }
    Guid ServiceUuid { get; }
    Guid NotifyUuid { get; }
    Guid WriteUuid { get; }
    Task<BmsStatus> ReadStatusAsync(GattChannel channel, CancellationToken ct);

    /// <summary>
    /// Sets the state of charge the BMS reports, e.g. to 100 % after a full charge when its
    /// coulomb counter has drifted. Throws <see cref="BmsPasswordException"/> when
    /// <paramref name="password"/> does not match the one stored in the BMS, and
    /// <see cref="NotSupportedException"/> when the protocol cannot do it.
    /// </summary>
    Task SetSocAsync(GattChannel channel, double percent, string password, CancellationToken ct) =>
        throw new NotSupportedException($"Setting the charge level is not supported on {Name} BMSes.");
}

/// <summary>The password given for a settings change does not match the BMS's.</summary>
public sealed class BmsPasswordException(string message) : Exception(message);

public static class BmsProtocols
{
    /// <summary>Creates fresh instances (protocols may keep per-connection state).</summary>
    public static IBmsProtocol[] CreateAll() => [new JbdProtocol(), new DalyProtocol()];

    /// <summary>The settings password BMSes ship with (the Daly app's "Verify PWD").</summary>
    public const string DefaultPassword = "123456";

    public static Guid Uuid16(ushort shortUuid) => new($"0000{shortUuid:x4}-0000-1000-8000-00805f9b34fb");
}
