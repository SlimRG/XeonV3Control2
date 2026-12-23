using System.Buffers.Binary;

namespace XeonV3Control.Core;

/// <summary>What a timing unlock would do, and why it is or is not possible.</summary>
public sealed record MemoryTimingUnlockPlan(bool CanApply, string Reason, int FileOffset,
    IReadOnlyList<int> ExpressionOffsets);

/// <summary>
/// Neutralizes the single EqIdVal condition that hides the memory timing menu.
/// The condition is rewritten to reference a question id that does not exist,
/// so it always evaluates to false. Every other byte of the module is kept and
/// the repacked FFS must keep its original size, otherwise nothing is returned.
/// </summary>
public static class MemoryTimingUnlock
{
    private const byte EqIdVal = 0x12;
    private const ushort ImpossibleQuestion = 0xFFFF;
    private const int ExpressionLength = 6;

    public static MemoryTimingUnlockPlan Plan(ReadOnlySpan<byte> image, CancellationToken token = default)
    {
        MemoryTimingReport report = MemoryTimingAnalyzer.Analyze(image, token);
        MemoryTimingControl[] targets = report.Controls
            .Where(control => control.TimingOverride && control.SuppressPatchable).ToArray();
        if (targets.Length == 0)
        {
            return new(false, "No patchable hidden timing override control was found.", 0, []);
        }
        if (targets.Select(control => (control.FileGuid, control.FileOffset)).Distinct().Count() != 1)
        {
            return new(false, "The timing controls live in several firmware files.", 0, []);
        }
        return new(true, string.Empty, targets[0].FileOffset,
            targets.Select(control => control.SuppressExpressionOffset).Distinct().ToArray());
    }

    public static byte[] Apply(ReadOnlySpan<byte> image, CancellationToken token = default)
    {
        MemoryTimingUnlockPlan plan = Plan(image, token);
        if (!plan.CanApply) throw new InvalidDataException(plan.Reason);
        BiosImage bios = BiosImageLoader.Analyze(image, cancellationToken: token);
        MemoryTimingReport report = MemoryTimingAnalyzer.Analyze(image, token);
        Guid fileGuid = report.Controls.First(control =>
            control.TimingOverride && control.SuppressPatchable).FileGuid;
        if (!AmiLzmaFfsEditor.TryLocateUniqueFile(image, bios, fileGuid, token, out var located))
        {
            throw new InvalidDataException("The timing module was not found exactly once.");
        }
        ReadOnlySpan<byte> ffs = image.Slice((int)located.File.Offset, (int)located.File.Size);
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(ffs, token,
            out byte[] expanded, out _, out _, out _))
        {
            throw new InvalidDataException("The timing module could not be expanded.");
        }
        byte[] patched = expanded.ToArray();
        foreach (int offset in plan.ExpressionOffsets)
        {
            if (offset <= 0 || offset > patched.Length - ExpressionLength ||
                patched[offset] != EqIdVal)
            {
                throw new InvalidDataException("The SuppressIf expression is not a single EqIdVal.");
            }
            BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(offset + 2), ImpossibleQuestion);
        }

        byte[] replacement = AmiLzmaFfsEditor.RepackFinalGuidedSection(ffs, patched, token);
        if (replacement.Length > ffs.Length)
        {
            throw new InvalidDataException("The unlocked module no longer fits its firmware file.");
        }
        if (replacement.Length < ffs.Length)
        {
            // Keep the FFS size: a RAW section absorbs the difference so no
            // neighbouring file has to move.
            int deficit = ffs.Length - replacement.Length;
            if (deficit < 4) throw new InvalidDataException("The unlocked module left no room for a pad section.");
            byte[] padded = new byte[ffs.Length];
            replacement.CopyTo(padded, 0);
            Span<byte> pad = padded.AsSpan(replacement.Length, deficit);
            pad.Fill(byte.MaxValue);
            pad[0] = (byte)deficit;
            pad[1] = (byte)(deficit >> 8);
            pad[2] = (byte)(deficit >> 16);
            pad[3] = 0x19; // EFI_SECTION_RAW
            replacement = padded;
        }
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(replacement, token,
            out byte[] verified, out _, out _, out _) || !verified.AsSpan().SequenceEqual(patched))
        {
            throw new InvalidDataException("The repacked timing module does not round-trip.");
        }

        byte[] output = image.ToArray();
        replacement.CopyTo(output, (int)located.File.Offset);
        BiosImageLoader.EnsureValidBiosImage(BiosImageLoader.Analyze(output, cancellationToken: token));
        return output;
    }
}
