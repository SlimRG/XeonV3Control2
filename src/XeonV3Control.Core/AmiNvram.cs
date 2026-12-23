using System.Buffers.Binary;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>
/// Reads AMI NVRAM variables from a SPI image. Each variable is an NVAR record:
/// a 4-byte signature, a 16-bit total size, a 7-byte header, an ASCII name and
/// the payload. The records form a chain inside the setup store FFS file.
/// </summary>
public static class AmiNvram
{
    private static readonly Guid SetupStoreGuid = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");
    private static ReadOnlySpan<byte> Signature => "NVAR"u8;

    public static IReadOnlyDictionary<string, byte[]> ReadVariables(ReadOnlySpan<byte> image, BiosImage bios,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(bios);
        var variables = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (AmiLzmaFfsEditor.TryLocateUniqueFile(image, bios, SetupStoreGuid, token, out var located) &&
            located.File.Offset >= 0 && located.File.Size > 0 &&
            located.File.Offset + located.File.Size <= image.Length)
        {
            Walk(image.Slice((int)located.File.Offset, (int)located.File.Size), variables, token);
        }
        if (!variables.ContainsKey("IntelSetup"))
        {
            // Fall back to the first NVAR chain: the store may sit in a volume
            // the FFS locator does not reach.
            Walk(image, variables, token);
        }
        return variables;
    }

    /// <summary>Parses a raw NVAR chain, for example one setup store FFS body.</summary>
    public static IReadOnlyDictionary<string, byte[]> ParseStore(ReadOnlySpan<byte> store,
        CancellationToken token = default)
    {
        var variables = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        Walk(store, variables, token);
        return variables;
    }

    private static void Walk(ReadOnlySpan<byte> store, Dictionary<string, byte[]> variables,
        CancellationToken token = default)
    {
        int position = store.IndexOf(Signature);
        while (position >= 0 && position + 11 <= store.Length)
        {
            token.ThrowIfCancellationRequested();
            // The store is not perfectly linear: skip erased or foreign records
            // until the next NVAR signature instead of giving up.
            if (!store[position..].StartsWith(Signature))
            {
                int next = store[(position + 1)..].IndexOf(Signature);
                if (next < 0) return;
                position += 1 + next;
                continue;
            }
            int size = BinaryPrimitives.ReadUInt16LittleEndian(store[(position + 4)..]);
            if (size < 11 || position + size > store.Length)
            {
                int next = store[(position + 1)..].IndexOf(Signature);
                if (next < 0) return;
                position += 1 + next;
                continue;
            }
            int nameLength = store.Slice(position + 11, Math.Min(64, store.Length - position - 11)).IndexOf((byte)0);
            if (nameLength > 0)
            {
                string name = Encoding.ASCII.GetString(store.Slice(position + 11, nameLength));
                int dataOffset = position + 11 + nameLength + 1;
                int dataLength = position + size - dataOffset;
                if (dataLength > 0 && name.All(character => character is >= ' ' and <= '~'))
                {
                    // The store keeps several mirrored copies; the first is the primary one.
                    variables.TryAdd(name, store.Slice(dataOffset, dataLength).ToArray());
                }
            }
            position += size;
        }
    }
}
