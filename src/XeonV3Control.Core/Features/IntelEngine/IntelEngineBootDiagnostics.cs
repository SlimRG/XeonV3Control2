using System.Buffers.Binary;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>
/// Parses the XV3BootDiag UEFI variable written by the TurboUnlock DXE driver:
/// the boot diagnostic text that the boot-time QR code encodes.
/// </summary>
public static class IntelEngineBootDiagnostics
{
    public const uint Magic = 0x44335856; // "XV3D"
    public const ushort Version = 2;
    public const ushort LegacyVersion = 1;
    public const int HeaderLength = 8;
    public const int TextCapacity = 1024;

    public static bool TryParse(ReadOnlySpan<byte> payload, out string text)
    {
        text = string.Empty;
        if (payload.Length <= HeaderLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(payload) != Magic)
        {
            return false;
        }
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
        if (version != Version && version != LegacyVersion) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]);
        if (length == 0 || length > TextCapacity || HeaderLength + length > payload.Length)
        {
            return false;
        }
        text = Encoding.ASCII.GetString(payload.Slice(HeaderLength, length));
        return true;
    }
}
