using System.Buffers.Binary;
using System.Text;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed record SmcWriteOutcome(
    bool Succeeded,
    bool UnsupportedFunction,
    int? AppliedValue,
    string Detail
);

public interface ISmcBackend : IDisposable
{
    bool IsConnected { get; }
    DriverCapabilities Capabilities { get; }
    bool TryOpenOrRefresh();
    PowerSnapshot? ReadSnapshot();
    SmcWriteOutcome SetChargeLimitFn7(int percent);
    SmcWriteOutcome SetChargeInhibit(bool inhibit);
    SmcWriteOutcome SetAdapterInhibit(bool inhibit);
    SmcWriteOutcome SetMagSafeLed(byte mode);
}

/// <summary>
/// Byte-exact wire codec matching KSLengYu/win11-m1pro Glass/drivers/AppleSmcGpio/AppleSmcGpioIoctl.h.
/// </summary>
public static class GlassSmcWireCodec
{
    public static readonly Guid AppleSmcInterfaceGuid = new("7f3ea6f2-96a4-4c0f-b6a8-2a8a55e0be26");

    public const uint DiagIoctl = 0x00480008u;
    public const uint DiagVersion = 3u;
    public const int DiagInSize = 24;
    public const int DiagOutSize = 80;
    public const int MaxReadBytes = 32;

    public const uint FnGetStatus = 1u;
    public const uint FnReadKey = 2u;
    public const uint FnGetKeyInfo = 3u;
    public const uint FnSetFanTarget = 4u;
    public const uint FnSetFanAuto = 5u;
    public const uint FnGetKeyByIndex = 6u;
    public const uint FnSetChargeLimit = 7u;

    public const uint FnSetChargeInhibit = 9u;
    public const uint FnSetAdapterInhibit = 10u;
    public const uint FnSetMagSafeLed = 11u;

    public static byte[] BuildInput(
        uint function,
        string? key = null,
        uint size = 0,
        uint fanIndex = 0,
        uint targetRpmBits = 0)
    {
        var buf = new byte[DiagInSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), DiagVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), function);
        if (!string.IsNullOrEmpty(key))
        {
            var padded = key.PadRight(4)[..4];
            Encoding.ASCII.GetBytes(padded, buf.AsSpan(8, 4));
        }
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), size);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), fanIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), targetRpmBits);
        return buf;
    }

    public readonly record struct DiagOutHeader(
        bool SessionUp,
        bool Crashed,
        ulong ShmemAddress,
        uint NotificationCount,
        uint LastResultCode,
        ulong ConnectedMask,
        uint Size,
        uint KeySize,
        string KeyTypeCode,
        uint KeyFlags
    );

    public static DiagOutHeader ParseHeader(ReadOnlySpan<byte> output)
    {
        if (output.Length < DiagOutSize)
            throw new ArgumentException($"APPLE_SMCGPIO_DIAG_OUT must be at least {DiagOutSize} bytes.");

        return new DiagOutHeader(
            SessionUp: BinaryPrimitives.ReadUInt32LittleEndian(output[0..4]) != 0,
            Crashed: BinaryPrimitives.ReadUInt32LittleEndian(output[4..8]) != 0,
            ShmemAddress: BinaryPrimitives.ReadUInt64LittleEndian(output[8..16]),
            NotificationCount: BinaryPrimitives.ReadUInt32LittleEndian(output[16..20]),
            LastResultCode: BinaryPrimitives.ReadUInt32LittleEndian(output[20..24]),
            ConnectedMask: BinaryPrimitives.ReadUInt64LittleEndian(output[24..32]),
            Size: BinaryPrimitives.ReadUInt32LittleEndian(output[32..36]),
            KeySize: BinaryPrimitives.ReadUInt32LittleEndian(output[68..72]),
            KeyTypeCode: Encoding.ASCII.GetString(output[72..76]),
            KeyFlags: BinaryPrimitives.ReadUInt32LittleEndian(output[76..80])
        );
    }

    public static ushort DecodeB0Rm(ReadOnlySpan<byte> bytes, bool bcf0SingleByte) =>
        bcf0SingleByte
            ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[..2])
            : BinaryPrimitives.ReadUInt16BigEndian(bytes[..2]);

    public static uint DecodeKeyCountBigEndian(ReadOnlySpan<byte> bytes) =>
        BinaryPrimitives.ReadUInt32BigEndian(bytes[..4]);

    public static double NormalizeAdapterWatts(uint raw) =>
        raw > 200u ? raw / 1000.0 : raw;
}
