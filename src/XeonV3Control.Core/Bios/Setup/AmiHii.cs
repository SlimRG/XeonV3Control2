using System.Buffers.Binary;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>Reads adjacent AMI form and English string packages in a decoded section.</summary>
internal static class AmiHii
{
    internal const int PackageHeaderSize = 4;

    internal static bool TryFindForms(ReadOnlySpan<byte> expanded, ref int cursor, CancellationToken token,
        out ReadOnlySpan<byte> forms, out int packageOffset, out List<string?> labels)
    {
        for (int offset = cursor; offset <= expanded.Length - 6; offset++)
        {
            if ((offset & 0x3fff) == 0)
            {
                token.ThrowIfCancellationRequested();
            }
            if (expanded[offset + 3] != 0x02 || expanded[offset + 4] != 0x0e ||
                (expanded[offset + 5] & 0x80) == 0)
            {
                continue;
            }

            int size = ReadUInt24(expanded[offset..]);
            if (size < 25 || size > expanded.Length - offset - PackageHeaderSize)
            {
                continue;
            }

            int next = offset + size;
            List<string?>? strings = null;
            while (next <= expanded.Length - PackageHeaderSize && expanded[next + 3] == 0x04)
            {
                int stringSize = ReadUInt24(expanded[next..]);
                if (stringSize < 47 || stringSize > expanded.Length - next)
                {
                    break;
                }
                ReadOnlySpan<byte> package = expanded.Slice(next, stringSize);
                if (package[46..].StartsWith("en-US\0"u8))
                {
                    if (strings is not null || !TryReadStrings(package, out strings))
                    {
                        strings = null;
                        break;
                    }
                }
                next += stringSize;
            }
            if (strings is null)
            {
                continue;
            }
            cursor = next;
            forms = expanded.Slice(offset, size);
            packageOffset = offset;
            labels = strings;
            return true;
        }
        forms = default;
        packageOffset = 0;
        labels = [];
        return false;
    }

    internal static bool TryReadStrings(ReadOnlySpan<byte> package, out List<string?> strings)
    {
        strings = [null]; // HII string identifiers start at one.
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(package[4..]);
        uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(package[8..]);
        if (headerSize < 52 || blocks < headerSize || blocks >= package.Length)
        {
            return false;
        }

        int cursor = (int)blocks;
        while (cursor < package.Length)
        {
            byte type = package[cursor++];
            if (type == 0x00)
            {
                return cursor == package.Length;
            }

            bool wordOperand = type is 0x16 or 0x20 or 0x21;
            if (wordOperand && package.Length - cursor < 2 || type == 0x22 && cursor == package.Length)
            {
                return false;
            }
            int operand = wordOperand ? ReadUInt16(package[cursor..]) : type == 0x22 ? package[cursor] : 0;
            cursor += wordOperand ? 2 : type == 0x22 ? 1 : 0;
            if (type == 0x20)
            {
                if (operand == 0 || operand >= strings.Count || strings.Count > ushort.MaxValue)
                {
                    return false;
                }
                strings.Add(strings[operand]);
                continue;
            }
            if (type is not (0x14 or 0x16 or 0x21 or 0x22))
            {
                return false;
            }

            int count = type == 0x14 ? 1 : operand;
            if (count > ushort.MaxValue + 1 - strings.Count)
            {
                return false;
            }
            for (int index = 0; index < count; index++)
            {
                if (type is 0x21 or 0x22)
                {
                    strings.Add(null);
                    continue;
                }

                int start = cursor;
                while (cursor <= package.Length - 2 && ReadUInt16(package[cursor..]) != 0)
                {
                    cursor += 2;
                }
                if (cursor > package.Length - 2)
                {
                    return false;
                }
                strings.Add(Encoding.Unicode.GetString(package[start..cursor]));
                cursor += 2;
            }
        }
        return false;
    }

    internal static bool TryReadOpcode(ReadOnlySpan<byte> forms, int offset, out ReadOnlySpan<byte> op, out bool opensScope)
    {
        op = default;
        opensScope = false;
        if (offset > forms.Length - 2)
        {
            return false;
        }
        int size = forms[offset + 1] & 0x7f;
        if (size < 2 || size > forms.Length - offset)
        {
            return false;
        }
        op = forms.Slice(offset, size);
        opensScope = (op[1] & 0x80) != 0;
        return true;
    }

    internal static string? StringAt(List<string?> strings, int id) => id < strings.Count ? strings[id] : null;

    internal static ushort ReadUInt16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);

    internal static int ReadUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;
}
