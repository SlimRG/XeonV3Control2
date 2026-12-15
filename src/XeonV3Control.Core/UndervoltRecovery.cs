using System.Text.Json;

namespace XeonV3Control.Core;

public enum UndervoltStage { Baseline, Trial, Guard, Ready, Final, Restoring, Paused, Failed }

/// <summary>Durable full-vector checkpoint. LastPassed is screening evidence, not proof of stability.
/// SessionId ties the journal to the result saved by the same run.</summary>
public sealed record UndervoltCheckpoint(UndervoltStage Stage, int Coordinate, UndervoltProfile Candidate,
    UndervoltProfile LastPassed, string HardwareKey, DateTimeOffset BootTime, DateTimeOffset Started,
    string SessionId = "")
{
    public const int StepMv = 5;
    public const int FirstMv = 15;
    public const int GuardMv = 20;
    // First trial for a coordinate starts at -FirstMv instead of one 5 mV step.
    public static int NextOffset(int passedMv) => passedMv == 0 ? -FirstMv : passedMv - StepMv;
    public int Coordinates => LastPassed.Count * UndervoltPackage.DomainCount;
    public bool IsValid => Enum.IsDefined(Stage) && LastPassed.Enabled && LastPassed.IsValid && Candidate.IsValid &&
        SamePackages(Candidate, LastPassed) && Coordinate >= 0 && Coordinate <= Coordinates &&
        (Stage != UndervoltStage.Trial || Coordinate < Coordinates) && !string.IsNullOrWhiteSpace(HardwareKey) &&
        IsStageConsistent();

    public static UndervoltCheckpoint ParseJournal(ReadOnlyMemory<byte> json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        UndervoltCheckpoint checkpoint = root.Deserialize<UndervoltCheckpoint>() ??
            throw new InvalidDataException("Invalid checkpoint.");
        if (root.TryGetProperty("SearchSa", out JsonElement legacy) && legacy.GetBoolean() &&
            Enum.IsDefined(checkpoint.Stage) && checkpoint.LastPassed.Enabled &&
            SamePackages(checkpoint.LastPassed, checkpoint.Candidate))
        {
            // A three-domain search cannot resume from its old trial or stability evidence.
            UndervoltProfile zero = UndervoltProfile.Create(Enumerable.Range(0, checkpoint.LastPassed.Count)
                .Select(i => new UndervoltPackage(checkpoint.LastPassed.Entry(i).Id, 0, 0)));
            checkpoint = checkpoint with
            {
                Stage = checkpoint.Stage is UndervoltStage.Paused or UndervoltStage.Failed
                    ? checkpoint.Stage : UndervoltStage.Baseline,
                Coordinate = 0,
                Candidate = zero,
                LastPassed = zero
            };
        }
        return checkpoint;
    }

    /// <summary>
    /// Checks that the durable stage agrees with both vectors. A journal that does not
    /// describe a state this search can actually produce is rejected before Resume.
    /// </summary>
    private bool IsStageConsistent()
    {
        // LastPassed is enabled, so Count is 1..4 and the coordinate is in range.
        int index = Coordinate % LastPassed.Count;
        int domain = Coordinate / LastPassed.Count;
        return Stage switch
        {
            // A trial is exactly one step below the last passed vector on its coordinate.
            UndervoltStage.Trial => Coordinate < Coordinates &&
                Candidate == LastPassed.WithOffset(index, domain, NextOffset(LastPassed.Entry(index).Offset(domain))),
            UndervoltStage.Guard => Coordinate < Coordinates && Candidate == Guard(LastPassed, Coordinate),
            UndervoltStage.Ready or UndervoltStage.Paused => Coordinate < Coordinates && Candidate == LastPassed,
            UndervoltStage.Final => Coordinate == Coordinates && Candidate == LastPassed,
            UndervoltStage.Baseline or UndervoltStage.Failed => Candidate == LastPassed,
            // A restore may hold any vector: the original voltages are what matters, not the journal.
            UndervoltStage.Restoring => true,
            _ => false
        };
    }
    public static bool SamePackages(UndervoltProfile a, UndervoltProfile b) => a.IsValid && b.IsValid &&
        a.Count == b.Count && Enumerable.Range(0, a.Count).All(i => a.Entry(i).Id == b.Entry(i).Id);
    public static int Limit(int domain) => domain switch { 0 => -100, 1 => -125, _ => throw new ArgumentOutOfRangeException(nameof(domain)) };
    public static UndervoltProfile Guard(UndervoltProfile last, int coordinate)
    {
        if (!last.Enabled || !last.IsValid || coordinate < 0 || coordinate >= last.Count * UndervoltPackage.DomainCount)
            throw new ArgumentOutOfRangeException(nameof(coordinate));
        int index = coordinate % last.Count, domain = coordinate / last.Count;
        return last.WithOffset(index, domain, Math.Min(0, last.Entry(index).Offset(domain) + GuardMv));
    }
    public (UndervoltProfile Profile, int Next) Resume(UndervoltProfile zero)
    {
        if (!IsValid || !SamePackages(zero, LastPassed) || Enumerable.Range(0, zero.Count).Any(i =>
            zero.Entry(i).CoreMv != 0 || zero.Entry(i).CacheMv != 0))
            throw new InvalidDataException("Undervolt checkpoint does not match CPU topology.");
        // A crash during a trial is inconclusive, but the trial is conservatively rejected.
        // Guard/final/restore interruption cannot isolate one coordinate, so start from zero.
        return Stage switch
        {
            UndervoltStage.Trial => (Guard(LastPassed, Coordinate), Coordinate + 1),
            UndervoltStage.Ready or UndervoltStage.Paused => (LastPassed, Coordinate),
            _ => (zero, 0)
        };
    }
}
