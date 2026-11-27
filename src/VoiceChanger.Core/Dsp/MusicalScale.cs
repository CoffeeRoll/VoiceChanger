namespace VoiceChanger.Core.Dsp;

/// <summary>Scales an auto-tune can snap to.</summary>
public enum ScaleType
{
    Chromatic,
    Major,
    NaturalMinor,
    HarmonicMinor,
    MajorPentatonic,
    MinorPentatonic,
    Blues,
    Dorian,
    Mixolydian,

    /// <summary>Notes picked one by one (see <see cref="Effects.AutoTuneEffect.CustomNotes"/>).</summary>
    Custom,
}

/// <summary>Which note a harmony voice sings against the melody: an interval within the scale, or none.</summary>
public enum HarmonyInterval
{
    Off,
    ThirdAbove,
    FourthAbove,
    FifthAbove,
    SixthAbove,
    OctaveAbove,
    ThirdBelow,
    FourthBelow,
    FifthBelow,
    SixthBelow,
    OctaveBelow,
}

/// <summary>Note, frequency and scale helpers. Notes are MIDI numbers: 60 is middle C (C4), 69 is A4.</summary>
public static class MusicalScale
{
    public static IReadOnlyList<string> NoteNames { get; } = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    /// <summary>Names of the harmony intervals, in <see cref="HarmonyInterval"/> order.</summary>
    public static IReadOnlyList<string> HarmonyNames { get; } =
        ["Off", "3rd above", "4th above", "5th above", "6th above", "Octave above", "3rd below", "4th below", "5th below", "6th below", "Octave below"];

    public static IReadOnlyList<string> ScaleNames { get; } =
        ["Chromatic", "Major", "Minor", "Harmonic minor", "Major pentatonic", "Minor pentatonic", "Blues", "Dorian", "Mixolydian", "Custom"];

    public static double FrequencyToNote(double frequency, double referenceA4 = 440) =>
        69 + 12 * Math.Log2(frequency / referenceA4);

    public static double NoteToFrequency(double note, double referenceA4 = 440) =>
        referenceA4 * Math.Pow(2, (note - 69) / 12);

    /// <summary>Pitch class from 0 (C) to 11 (B).</summary>
    public static int PitchClass(int note) => ((note % 12) + 12) % 12;

    /// <summary>Name with octave, e.g. "A4" or "C#3".</summary>
    public static string NoteName(int note) => NoteNames[PitchClass(note)] + (int)Math.Floor(note / 12.0 - 1);

    /// <summary>Bit mask of the pitch classes in a scale (bit 0 = C). Custom scales have no fixed notes.</summary>
    public static int ScaleMask(ScaleType scale, int root)
    {
        if (scale == ScaleType.Custom)
        {
            throw new ArgumentException("A custom scale has no fixed notes.", nameof(scale));
        }

        int[] steps = scale switch
        {
            ScaleType.Chromatic => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
            ScaleType.Major => [0, 2, 4, 5, 7, 9, 11],
            ScaleType.NaturalMinor => [0, 2, 3, 5, 7, 8, 10],
            ScaleType.HarmonicMinor => [0, 2, 3, 5, 7, 8, 11],
            ScaleType.MajorPentatonic => [0, 2, 4, 7, 9],
            ScaleType.MinorPentatonic => [0, 3, 5, 7, 10],
            ScaleType.Blues => [0, 3, 5, 6, 7, 10],
            ScaleType.Dorian => [0, 2, 3, 5, 7, 9, 10],
            ScaleType.Mixolydian => [0, 2, 4, 5, 7, 9, 10],
            _ => throw new ArgumentOutOfRangeException(nameof(scale), scale, null),
        };

        int mask = 0;
        foreach (int step in steps)
        {
            mask |= 1 << PitchClass(root + step);
        }

        return mask;
    }

    public static bool IsInScale(int note, int mask) => (mask & (1 << PitchClass(note))) != 0;

    /// <summary>The note names in a mask, e.g. "C D E G A".</summary>
    public static string FormatNotes(int mask) =>
        string.Join(" ", Enumerable.Range(0, 12).Where(pc => (mask & (1 << pc)) != 0).Select(pc => NoteNames[pc]));

    /// <summary>Number of notes in a mask.</summary>
    public static int CountNotes(int mask) => System.Numerics.BitOperations.PopCount((uint)(mask & 0xFFF));

    /// <summary>
    /// Describes a shift in whole octaves plus the remaining semitones, e.g. "+1 octave",
    /// "+1 octave +3 semitones", "-2 octaves" or "+5 semitones".
    /// </summary>
    public static string FormatInterval(int semitones)
    {
        if (semitones == 0)
        {
            return "0 semitones";
        }

        string sign = semitones > 0 ? "+" : "-";
        int size = Math.Abs(semitones);
        int octaves = size / 12;
        int rest = size % 12;

        string octavePart = octaves == 0 ? "" : $"{sign}{octaves} octave{(octaves == 1 ? "" : "s")}";
        string semitonePart = rest == 0 ? "" : $"{sign}{rest} semitone{(rest == 1 ? "" : "s")}";
        return octavePart.Length > 0 && semitonePart.Length > 0 ? $"{octavePart} {semitonePart}" : octavePart + semitonePart;
    }

    /// <summary>
    /// The note a harmony voice sings against a melody note: the note of the scale that makes the
    /// interval with it, so that harmonies stay in the key. In C major a third above C is E (four
    /// semitones) and a third above D is F (three); a fifth above B is F. With all twelve notes
    /// allowed the major interval is used (a third is four semitones, a sixth nine). Where the scale
    /// has no note at that distance (pentatonic scales skip some), the nearest note of the scale.
    /// </summary>
    public static int HarmonyNote(int melody, int mask, HarmonyInterval interval)
    {
        if ((mask & 0xFFF) == 0)
        {
            throw new ArgumentException("The scale must contain at least one note.", nameof(mask));
        }

        // Sizes in semitones, the usual one first (constant data: no allocation on the audio thread).
        ReadOnlySpan<int> sizes = interval switch
        {
            HarmonyInterval.Off => [0],
            HarmonyInterval.ThirdAbove => [4, 3],
            HarmonyInterval.FourthAbove => [5, 6, 4],
            HarmonyInterval.FifthAbove => [7, 6, 8],
            HarmonyInterval.SixthAbove => [9, 8],
            HarmonyInterval.OctaveAbove => [12],
            HarmonyInterval.ThirdBelow => [-4, -3],
            HarmonyInterval.FourthBelow => [-5, -6, -4],
            HarmonyInterval.FifthBelow => [-7, -6, -8],
            HarmonyInterval.SixthBelow => [-9, -8],
            HarmonyInterval.OctaveBelow => [-12],
            _ => throw new ArgumentOutOfRangeException(nameof(interval), interval, null),
        };

        if (interval == HarmonyInterval.Off)
        {
            return melody;
        }

        foreach (int size in sizes)
        {
            if (IsInScale(melody + size, mask))
            {
                return melody + size;
            }
        }

        // The nearest scale note to the usual size (the wider one first), but never the melody note itself.
        int wanted = melody + sizes[0];
        int outward = Math.Sign(sizes[0]);
        for (int distance = 1; distance <= 12; distance++)
        {
            int wider = wanted + distance * outward;
            int narrower = wanted - distance * outward;
            if (wider != melody && IsInScale(wider, mask))
            {
                return wider;
            }

            if (narrower != melody && IsInScale(narrower, mask))
            {
                return narrower;
            }
        }

        return wanted;
    }

    /// <summary>
    /// The scale note closest to <paramref name="note"/>. To avoid flickering between two notes when
    /// the voice sits halfway between them, <paramref name="current"/> is kept unless another note is
    /// closer by more than <paramref name="hysteresis"/> semitones.
    /// </summary>
    public static int Nearest(double note, int mask, int? current = null, double hysteresis = 0)
    {
        if ((mask & 0xFFF) == 0)
        {
            throw new ArgumentException("The scale must contain at least one note.", nameof(mask));
        }

        int centre = (int)Math.Round(note);
        int best = centre;
        double bestDistance = double.MaxValue;
        for (int candidate = centre - 6; candidate <= centre + 6; candidate++)
        {
            double distance = Math.Abs(candidate - note);
            if (IsInScale(candidate, mask) && distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        if (current is int held && held != best && IsInScale(held, mask) &&
            Math.Abs(held - note) <= bestDistance + hysteresis)
        {
            return held;
        }

        return best;
    }
}
