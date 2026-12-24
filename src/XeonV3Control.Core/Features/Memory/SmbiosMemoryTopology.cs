using System.Diagnostics;
using System.Text.RegularExpressions;

namespace XeonV3Control.Core;

/// <summary>One physical memory slot as reported by SMBIOS type 17.</summary>
public sealed record SmbiosMemorySlot(string Locator, string BankLocator, SmbiosMemoryDevice Device);

/// <summary>
/// A heuristic channel grouping inferred from SMBIOS Locator/BankLocator strings.
/// Empty Channel or null Socket means the firmware strings did not identify them.
/// </summary>
public sealed record SmbiosMemoryChannelGroup(int? Socket, string Channel,
    IReadOnlyList<SmbiosMemorySlot> Slots)
{
    public bool SocketKnown => Socket is not null;
    public bool ChannelKnown => Channel.Length != 0;
}

/// <summary>
/// Groups SMBIOS memory devices by a best-effort socket/channel heuristic. The raw
/// locator strings are always preserved so an unrecognized layout is shown as
/// "not determined" instead of being guessed into a channel.
/// </summary>
public static class SmbiosMemoryTopology
{
    // Underscore and hyphen are common separators in firmware strings
    // ("CPU1_DIMM_B1", "P1-DIMMA1"), so use alphanumeric boundaries.
    private static readonly Regex SocketPattern = new(
        @"(?<![A-Z0-9])(?:CPU|SOCKET|SOC|PROC|P|NODE)[\s_\-]*(\d+)(?![A-Z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ChannelTokenPattern = new(
        @"(?<![A-Z0-9])(?:CHANNEL|CH)[\s_\-]*([A-Z0-9]+)(?![A-Z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DimmChannelPattern = new(
        @"(?<![A-Z0-9])DIMM[\s_\-]?([A-Z])(?:\d+)?(?![A-Z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlyList<SmbiosMemoryChannelGroup> Group(IReadOnlyList<SmbiosMemoryDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var buckets = new List<(int? Socket, string Channel, List<SmbiosMemorySlot> Slots)>();
        foreach (SmbiosMemoryDevice device in devices)
        {
            string combined = device.BankLocator + " " + device.Locator;
            int? socket = ParseSocket(combined);
            string channel = ParseChannel(combined);
            int index = buckets.FindIndex(bucket =>
                bucket.Socket == socket && string.Equals(bucket.Channel, channel, StringComparison.Ordinal));
            if (index < 0)
            {
                var slots = new List<SmbiosMemorySlot>();
                buckets.Add((socket, channel, slots));
                index = buckets.Count - 1;
            }
            buckets[index].Slots.Add(new(device.Locator, device.BankLocator, device));
        }
        return buckets.Select(bucket =>
            new SmbiosMemoryChannelGroup(bucket.Socket, bucket.Channel, bucket.Slots.ToArray())).ToArray();
    }

    private static int? ParseSocket(string text)
    {
        Match match = SocketPattern.Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, out int socket) ? socket : null;
    }

    private static string ParseChannel(string text)
    {
        Match explicitChannel = ChannelTokenPattern.Match(text);
        if (explicitChannel.Success)
        {
            return explicitChannel.Groups[1].Value.ToUpperInvariant();
        }
        Match dimmChannel = DimmChannelPattern.Match(text);
        return dimmChannel.Success ? dimmChannel.Groups[1].Value.ToUpperInvariant() : string.Empty;
    }
}
