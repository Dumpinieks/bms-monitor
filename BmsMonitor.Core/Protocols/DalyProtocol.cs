using BmsMonitor.Ble;

namespace BmsMonitor.Protocols;

/// <summary>
/// Daly BMS ("SMART BMS" app by Daly).
/// Request:  A5 addr cmd 08 [8 bytes] sum   (addr 0x40; some firmwares expect 0x80 over Bluetooth)
/// Response: A5 01 cmd 08 [8 bytes] sum, sum = low byte of the sum of all preceding bytes
///
/// Newer Bluetooth modules ("DL-…") also speak Modbus on the same characteristics:
/// D2 03 regHi regLo countHi countLo crcLo crcHi, answered by D2 03 byteCount [data] crcLo crcHi
/// (CRC-16/Modbus). Only used here to read the settings password; readings stay on the A5
/// protocol, which every Daly board answers.
/// </summary>
public sealed class DalyProtocol : IBmsProtocol
{
    const byte Start = 0xA5, FrameLength = 13;
    const byte CmdSoc = 0x90, CmdTemperature = 0x92, CmdMosfet = 0x93, CmdStatus = 0x94, CmdSetSoc = 0x21;
    const byte ModbusAddress = 0xD2, ModbusRead = 0x03;
    const ushort RegisterPassword = 0xC9; // 3 registers, 6 ASCII characters
    static readonly byte[] CandidateAddresses = [0x40, 0x80];
    static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(4);
    static readonly TimeSpan ModbusTimeout = TimeSpan.FromSeconds(2);

    byte? _address;
    // Optional commands that timed out once are not asked again on this connection.
    readonly HashSet<byte> _unsupported = [];

    public string Name => "Daly";
    public Guid ServiceUuid => BmsProtocols.Uuid16(0xFFF0);
    public Guid NotifyUuid => BmsProtocols.Uuid16(0xFFF1);
    public Guid WriteUuid => BmsProtocols.Uuid16(0xFFF2);

    public async Task<BmsStatus> ReadStatusAsync(GattChannel channel, CancellationToken ct)
    {
        // 0x90: total voltage (0.1 V), current (0.1 A, offset 30000), SOC (0.1 %)
        var soc = await RequestSocAsync(channel, ct);
        var status = new BmsStatus(
            SocPercent: U16(soc, 6) / 10.0,
            VoltageV: U16(soc, 0) / 10.0,
            CurrentA: (U16(soc, 4) - 30000) / 10.0);

        // 0x93: state, charge MOS, discharge MOS, life, remaining capacity (mAh, u32)
        if (await RequestOptionalAsync(channel, CmdMosfet, ct) is { } mos)
            status = status with { RemainingAh = (uint)(mos[4] << 24 | mos[5] << 16 | mos[6] << 8 | mos[7]) / 1000.0 };

        // 0x92: max temperature, its sensor, min temperature, its sensor (°C, offset 40)
        if (await RequestOptionalAsync(channel, CmdTemperature, ct) is { } temp)
            status = status with { TemperaturesC = temp[0] == temp[2] ? [temp[0] - 40] : [temp[0] - 40, temp[2] - 40] };

        // 0x94: cell count, sensor count, charger, load, DIO, cycles (u16)
        if (await RequestOptionalAsync(channel, CmdStatus, ct) is { } st)
            status = status with { Cycles = U16(st, 5) };

        return status;
    }

    /// <summary>
    /// The Daly app's password is not sent to the BMS: the app reads the code stored in it and
    /// compares locally, and the BMS takes the write either way. This does the same. A board that
    /// does not answer the Modbus read (older, A5-only modules) has no code to check against.
    /// The write itself is A5 command 0x21 - six date/time bytes, left zero, then the SOC in 0.1 %.
    /// </summary>
    public async Task SetSocAsync(GattChannel channel, double percent, string password, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(percent, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 100);

        if (await ReadPasswordAsync(channel, ct) is { Length: > 0 } stored && stored != password)
            throw new BmsPasswordException("The BMS password is not correct.");

        await RequestSocAsync(channel, ct); // finds the bus address if no read has yet
        var tenths = (ushort)Math.Round(percent * 10);
        await channel.SendAsync(BuildRequest(_address!.Value, CmdSetSoc, [0, 0, 0, 0, 0, 0, (byte)(tenths >> 8), (byte)tenths]), ct);
        // Some firmwares acknowledge with a 0x21 frame and some say nothing; read it back instead.
        await channel.ReceiveFrameAsync(b => ExtractFrame(b, CmdSetSoc), TimeSpan.FromSeconds(1), ct);

        double reported = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            reported = U16(await RequestSocAsync(channel, ct), 6) / 10.0;
            if (Math.Abs(reported - percent) <= 1)
                return;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        throw new IOException($"The BMS did not take the new charge level; it still reports {reported:0.#}%.");
    }

    async Task<byte[]> RequestSocAsync(GattChannel channel, CancellationToken ct)
    {
        foreach (var address in _address is { } known ? [known] : CandidateAddresses)
        {
            if (await RequestAsync(channel, address, CmdSoc, ct) is { } data)
            {
                _address = address;
                return data;
            }
        }
        throw new TimeoutException("Daly BMS did not answer the SOC request.");
    }

    async Task<byte[]?> RequestOptionalAsync(GattChannel channel, byte cmd, CancellationToken ct)
    {
        if (_address is not { } address || _unsupported.Contains(cmd))
            return null;
        var data = await RequestAsync(channel, address, cmd, ct);
        if (data is null)
            _unsupported.Add(cmd);
        return data;
    }

    static async Task<byte[]?> RequestAsync(GattChannel channel, byte address, byte cmd, CancellationToken ct)
    {
        await channel.SendAsync(BuildRequest(address, cmd), ct);
        var frame = await channel.ReceiveFrameAsync(b => ExtractFrame(b, cmd), ResponseTimeout, ct);
        return frame?[4..12];
    }

    /// <summary>The settings password stored in the BMS, or null when it does not speak Modbus.</summary>
    static async Task<string?> ReadPasswordAsync(GattChannel channel, CancellationToken ct)
    {
        byte[] body = [ModbusAddress, ModbusRead, RegisterPassword >> 8, RegisterPassword & 0xFF, 0x00, 0x03];
        var crc = Crc16(body);
        await channel.SendAsync([.. body, (byte)crc, (byte)(crc >> 8)], ct);
        var frame = await channel.ReceiveFrameAsync(ExtractModbusRead, ModbusTimeout, ct);
        if (frame is null)
            return null;
        // ASCII, padded with zeros or spaces.
        return new string(frame[3..^2].Where(b => b is >= 32 and < 127).Select(b => (char)b).ToArray()).Trim();
    }

    static int U16(byte[] d, int i) => d[i] << 8 | d[i + 1];

    static byte[] BuildRequest(byte address, byte cmd, ReadOnlySpan<byte> data = default)
    {
        var frame = new byte[FrameLength];
        frame[0] = Start;
        frame[1] = address;
        frame[2] = cmd;
        frame[3] = 0x08;
        data.CopyTo(frame.AsSpan(4, 8));
        frame[12] = Checksum(frame);
        return frame;
    }

    static byte Checksum(byte[] frame)
    {
        var sum = 0;
        for (var i = 0; i < FrameLength - 1; i++) sum += frame[i];
        return (byte)sum;
    }

    static byte[]? ExtractFrame(List<byte> buf, byte cmd)
    {
        while (true)
        {
            var start = buf.IndexOf(Start);
            if (start < 0) { buf.Clear(); return null; }
            buf.RemoveRange(0, start);
            if (buf.Count < FrameLength) return null;

            var frame = buf.GetRange(0, FrameLength).ToArray();
            if (frame[2] == cmd && frame[3] == 0x08 && frame[12] == Checksum(frame))
            {
                buf.RemoveRange(0, FrameLength);
                return frame;
            }
            buf.RemoveAt(0);
        }
    }

    static byte[]? ExtractModbusRead(List<byte> buf)
    {
        while (true)
        {
            var start = buf.IndexOf(ModbusAddress);
            if (start < 0) { buf.Clear(); return null; }
            buf.RemoveRange(0, start);
            if (buf.Count < 3) return null;

            var total = 3 + buf[2] + 2;
            if (buf[1] == ModbusRead && buf.Count < total) return null;

            if (buf[1] == ModbusRead)
            {
                var frame = buf.GetRange(0, total).ToArray();
                if (Crc16(frame.AsSpan(0, total - 2)) == (frame[^2] | frame[^1] << 8))
                {
                    buf.RemoveRange(0, total);
                    return frame;
                }
            }
            buf.RemoveAt(0);
        }
    }

    /// <summary>CRC-16/Modbus: polynomial 0xA001 (reflected), initial value 0xFFFF; sent low byte first.</summary>
    static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (ushort)(crc >> 1 ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }
}
