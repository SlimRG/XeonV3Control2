using System.Text;

namespace XeonV3Control.Core;

/// <summary>
/// Board identities captured from the live Intel Engine region before a donor write, so the
/// MAC address, serial number and ME/SPS identity survive the replacement. Offsets are
/// recorded so <see cref="IntelEngineIdentityInspector.Restore"/> can patch a donor that
/// shares the same Engine layout.
/// </summary>
public sealed record IntelEngineIdentity(
    string? MacAddress,
    string? SerialNumber,
    int MacOffset,
    int SerialOffset)
{
    public bool HasIdentity => MacAddress is not null || SerialNumber is not null;
}

/// <summary>
/// Best-effort, fail-closed capture of the board identities that live inside the Intel
/// Engine (ME/SPS) region. The MAC is a 6-byte value in the CSME FLR "Gbe" area at the
/// front of the region; the serial is an ASCII field in the PSV identity area. Capture
/// returns null when neither field is present, and Restore only patches fields that were
/// actually captured, so a donor without a recognizable identity is left untouched.
/// </summary>
public static class IntelEngineIdentityInspector
{
    // The CSME FLR "Gbe" area carries the board MAC a few bytes into the Engine region, and
    // the PSV identity area carries the serial one page in. Both are best-effort for the
    // X99 F8D/X10 layout and fail closed when a field is absent or invalid; the offsets are
    // fixed so Restore patches a donor that shares the same Engine layout.
    private const int MacOffset = 0x30;
    private const int SerialOffset = 0x1000;
    private const int SerialFieldMin = 4;
    private const int SerialFieldMax = 40;

    public static IntelEngineIdentity? Capture(ReadOnlySpan<byte> engine)
    {
        if (engine.IsEmpty)
        {
            return null;
        }

        string? mac = null;
        int macOffset = -1;
        if (engine.Length >= MacOffset + 6)
        {
            ReadOnlySpan<byte> candidate = engine.Slice(MacOffset, 6);
            if (IsPlausibleMac(candidate))
            {
                mac = FormatMac(candidate);
                macOffset = MacOffset;
            }
        }

        string? serial = null;
        int serialOffset = -1;
        if (engine.Length >= SerialOffset + SerialFieldMin)
        {
            int end = SerialOffset;
            int limit = Math.Min(engine.Length, SerialOffset + SerialFieldMax);
            while (end < limit && IsPrintableAscii(engine[end]))
            {
                end++;
            }

            int length = end - SerialOffset;
            if (length is >= SerialFieldMin and <= SerialFieldMax &&
                LooksLikeSerial(engine.Slice(SerialOffset, length)))
            {
                serial = Encoding.ASCII.GetString(engine.Slice(SerialOffset, length));
                serialOffset = SerialOffset;
            }
        }

        return mac is null && serial is null
            ? null
            : new IntelEngineIdentity(mac, serial, macOffset, serialOffset);
    }

    /// <summary>Patches the captured identities into a donor region with the same layout.</summary>
    public static void Restore(byte[] target, IntelEngineIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(identity);

        if (identity.MacAddress is not null && identity.MacOffset >= 0 &&
            identity.MacOffset + 6 <= target.Length &&
            TryParseMac(identity.MacAddress, out byte[] mac))
        {
            mac.CopyTo(target.AsSpan(identity.MacOffset, 6));
        }

        if (identity.SerialNumber is not null && identity.SerialOffset >= 0)
        {
            byte[] serial = Encoding.ASCII.GetBytes(identity.SerialNumber);
            if (identity.SerialOffset + serial.Length + 1 <= target.Length)
            {
                serial.CopyTo(target, identity.SerialOffset);
                target[identity.SerialOffset + serial.Length] = 0;
            }
        }
    }

    private static bool IsPlausibleMac(ReadOnlySpan<byte> mac)
    {
        if (mac[0] is 0x00 or 0xFF)
        {
            return false;
        }
        for (int i = 1; i < mac.Length; i++)
        {
            if (mac[i] != mac[0])
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsPrintableAscii(byte value) => value is >= 0x20 and <= 0x7E;

    private static bool LooksLikeSerial(ReadOnlySpan<byte> field)
    {
        bool hasDigit = false;
        bool hasLetter = false;
        foreach (byte value in field)
        {
            if (value is >= (byte)'0' and <= (byte)'9') hasDigit = true;
            if (value is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z')) hasLetter = true;
        }
        return hasDigit && hasLetter;
    }

    private static string FormatMac(ReadOnlySpan<byte> mac)
    {
        var sb = new StringBuilder(17);
        for (int i = 0; i < mac.Length; i++)
        {
            if (i > 0) sb.Append(':');
            sb.Append(mac[i].ToString("X2"));
        }
        return sb.ToString();
    }

    private static bool TryParseMac(string text, out byte[] mac)
    {
        mac = [];
        string[] parts = text.Split(':');
        if (parts.Length != 6) return false;
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (parts[i].Length != 2 ||
                !byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out byte value))
            {
                return false;
            }
            bytes[i] = value;
        }
        mac = bytes;
        return true;
    }
}
