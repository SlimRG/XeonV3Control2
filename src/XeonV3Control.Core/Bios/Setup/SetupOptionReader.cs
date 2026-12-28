namespace XeonV3Control.Core;

/// <summary>Current value of a platform Setup option that a large BAR window needs.</summary>
public sealed record SetupOptionValue(string Prompt, bool Supported, byte Value, string Label);

/// <summary>Public read-only access to the Above 4G / CSM Setup values.</summary>
public static class SetupOptionReader
{
    public static SetupOptionValue[] Read(ReadOnlySpan<byte> image, CancellationToken token = default) =>
        Read(image, BiosImageLoader.Analyze(image, cancellationToken: token), token);

    /// <summary>Reads the values from an already analyzed image (the bytes must match it).</summary>
    public static SetupOptionValue[] Read(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(bios);
        if (!AmiSetupEditor.TryRead(image, bios, token, out IReadOnlyList<(HiiSetupQuestion Question, byte Current)> values))
            return AmiSetupEditor.ReadablePrompts
                .Select(prompt => new SetupOptionValue(prompt, false, 0, string.Empty)).ToArray();
        return values.Select(item => new SetupOptionValue(item.Question.Prompt, true, item.Current,
            item.Question.Options.FirstOrDefault(option => option.Value == item.Current)?.Label ?? string.Empty)).ToArray();
    }
}
