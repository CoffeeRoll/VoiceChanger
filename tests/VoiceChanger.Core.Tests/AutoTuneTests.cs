using VoiceChanger.Core.Dsp;
using VoiceChanger.Core.Effects;
using static VoiceChanger.Core.Tests.SignalHelpers;

namespace VoiceChanger.Core.Tests;

public class PitchCorrectionTests
{
    [Fact]
    public void Every_pulse_is_corrected_from_its_own_period()
    {
        var periods = new List<double>();
        var shifter = new PsolaPitchShifter(1, 48000)
        {
            Correction = (period, _) =>
            {
                if (period > 0)
                {
                    periods.Add(period);
                }

                // Pull every pulse to exactly 250 Hz.
                return period > 0 ? period / (48000 / 250.0) : 1;
            },
        };
        var signal = PitchDetectorTests.Voice(200, 48000, 96000);
        ProcessInBlocks(signal, 1, 480, block => shifter.Process(block.Span));

        // One call per grain laid down: 250 a second.
        Assert.InRange(periods.Count, 470, 510);
        Assert.All(periods.Skip(5), p => Assert.Equal(240, p, 0.5));
        Assert.Equal(250, DominantFrequency(signal.AsSpan(48000), 48000), 0.5);
    }

    [Fact]
    public void Every_pulse_is_measured_well_before_it_is_moved()
    {
        double latestSeen = double.NaN;
        double shortestLead = double.MaxValue;
        var shifter = new PsolaPitchShifter(1, 48000);
        shifter.Observer = (period, time) =>
        {
            if (period > 0)
            {
                latestSeen = double.IsNaN(latestSeen) ? time : Math.Max(latestSeen, time);
            }
        };
        shifter.Correction = (period, time) =>
        {
            if (period > 0 && time > 4800)
            {
                shortestLead = Math.Min(shortestLead, latestSeen - time);
            }

            return 1;
        };

        foreach (double frequency in new[] { 110.0, 200, 400 })
        {
            latestSeen = double.NaN;
            shortestLead = double.MaxValue;
            shifter.Reset();
            var signal = PitchDetectorTests.Voice(frequency, 48000, 48000);
            ProcessInBlocks(signal, 1, 480, block => shifter.Process(block.Span));

            // A note tracker sees at least 7 ms of what comes next (more for higher voices).
            Assert.InRange(shortestLead, 0.007 * 48000, 0.03 * 48000);
        }
    }

    [Fact]
    public void Handles_ratios_that_keep_crossing_one()
    {
        var shifter = new PsolaPitchShifter(1, 48000)
        {
            Correction = (_, time) => time / 4800 % 2 < 1 ? 1.03 : 0.97,
        };
        var signal = PitchDetectorTests.Voice(200, 48000, 96000);
        double inputLevel = Rms(signal);
        ProcessInBlocks(signal, 1, 240, block => shifter.Process(block.Span));

        Assert.Equal(1, Rms(signal.AsSpan(24000)) / inputLevel, 0.05);
        Assert.All(signal, s => Assert.InRange(s, -0.6f, 0.6f));
    }
}

public class PartialPresetTests
{
    [Fact]
    public void Partial_presets_keep_unlisted_settings()
    {
        var autoTune = new AutoTuneEffect();
        autoTune.Key.Value = 9;
        autoTune.Scale.Value = (int)ScaleType.NaturalMinor;

        autoTune.ApplyPreset(autoTune.Presets.Single(p => p.Name == "Hard tune"));

        Assert.Equal(0, autoTune.RetuneSpeed.Value);
        Assert.Equal(9, autoTune.Key.Value);
        Assert.Equal((int)ScaleType.NaturalMinor, autoTune.Scale.Value);
        Assert.Equal("Hard tune", autoTune.FindMatchingPreset()?.Name);
    }

    [Fact]
    public void Full_presets_still_reset_unlisted_settings()
    {
        var eq = new EqualizerEffect();
        eq.Bands[0].Value = 5;
        eq.ApplyPreset(eq.Presets.Single(p => p.Name == "Treble boost"));
        Assert.Equal(0, eq.Bands[0].Value);
        Assert.Equal("Treble boost", eq.FindMatchingPreset()?.Name);

        eq.Bands[0].Value = 1;
        Assert.Null(eq.FindMatchingPreset());
    }
}

public class AutoTuneEffectTests
{
    private const int SampleRate = 48000;

    private static (AutoTuneEffect Effect, float[] Output) Run(Func<double, double> frequencyAt, double seconds, Action<AutoTuneEffect>? setup = null, int channels = 1)
    {
        var effect = new AutoTuneEffect();
        setup?.Invoke(effect);
        effect.Prepare(SampleRate, channels);

        int frames = (int)(SampleRate * seconds);
        var signal = new float[frames * channels];
        double phase = 0;
        for (int i = 0; i < frames; i++)
        {
            phase += 2 * Math.PI * frequencyAt((double)i / SampleRate) / SampleRate;
            double value = 0;
            for (int h = 1; h <= 10; h++)
            {
                value += Math.Sin(h * phase) / h;
            }

            for (int ch = 0; ch < channels; ch++)
            {
                signal[i * channels + ch] = (float)(0.2 * value);
            }
        }

        ProcessInBlocks(signal, channels, 480, block => effect.Process(block.Span));
        return (effect, signal);
    }

    private static double Cents(double frequency, double reference) => 1200 * Math.Log2(frequency / reference);

    [Theory]
    [InlineData(452, 440)] // A4 sung 47 cents sharp
    [InlineData(428, 440)] // A4 sung 48 cents flat
    [InlineData(103, 103.83)] // low male voice, G#2
    public void Chromatic_mode_pulls_to_the_nearest_semitone(double sung, double expected)
    {
        var (effect, output) = Run(_ => sung, 1.2);
        Assert.InRange(Cents(DominantFrequency(output.AsSpan(SampleRate / 2), SampleRate), expected), -3, 3);

        var reading = effect.Reading;
        Assert.True(reading.IsVoiced);
        Assert.InRange(Cents(reading.InputFrequency, sung), -3, 3);
        Assert.Equal((int)Math.Round(MusicalScale.FrequencyToNote(expected)), reading.TargetNote);
        Assert.Equal(reading.TargetNote, reading.OutputNote, 0.05);
    }

    [Theory]
    [InlineData(0, ScaleType.Major, 270, 261.63)]          // C4 + 55 cents → C (C# not in C major)
    [InlineData(0, ScaleType.Major, 285, 293.66)]          // C#4 + 48 cents → D
    [InlineData(9, ScaleType.MinorPentatonic, 300, 293.66)] // A minor pentatonic has D, not D#/E
    public void Snaps_to_notes_of_the_key_and_scale(int key, ScaleType scale, double sung, double expected)
    {
        var (_, output) = Run(_ => sung, 1.2, e =>
        {
            e.Key.Value = key;
            e.Scale.Value = (int)scale;
        });
        Assert.InRange(Cents(DominantFrequency(output.AsSpan(SampleRate / 2), SampleRate), expected), -3, 3);
    }

    [Theory]
    [InlineData(300, 329.63)] // D4 +37 cents: no D in C-E-G, E is closer than C
    [InlineData(285, 261.63)] // C#4 +48 cents: C is closer than E
    [InlineData(370, 392.00)] // F#4 +2 cents: only G is near
    public void Custom_notes_are_the_only_targets(double sung, double expected)
    {
        int cMajorTriad = (1 << 0) | (1 << 4) | (1 << 7);
        var (effect, output) = Run(_ => sung, 1.2, e =>
        {
            e.Scale.Value = (int)ScaleType.Custom;
            e.CustomNotes.Value = cMajorTriad;
        });

        Assert.Equal(cMajorTriad, effect.ScaleMask);
        Assert.Equal("C E G", effect.CustomNotes.FormattedValue);
        Assert.InRange(Cents(DominantFrequency(output.AsSpan(SampleRate / 2), SampleRate), expected), -3, 3);
    }

    [Fact]
    public void Toggling_a_note_starts_a_custom_scale_from_the_current_one()
    {
        var effect = new AutoTuneEffect();
        effect.Key.Value = 9;
        effect.Scale.Value = (int)ScaleType.NaturalMinor;
        int aMinor = MusicalScale.ScaleMask(ScaleType.NaturalMinor, 9);

        // Adding G# to A minor gives the notes of A harmonic minor plus G.
        Assert.True(effect.ToggleNote(8));
        Assert.Equal((int)ScaleType.Custom, effect.Scale.Value);
        Assert.Equal(aMinor | (1 << 8), effect.ScaleMask);
        Assert.Equal("C D E F G G# A B", effect.CustomNotes.FormattedValue);

        // ...and then G again leaves exactly A harmonic minor.
        Assert.True(effect.ToggleNote(7));
        Assert.Equal(MusicalScale.ScaleMask(ScaleType.HarmonicMinor, 9), effect.ScaleMask);

        // The key only matters for the named scales.
        Assert.False(effect.Key.IsAvailable);
        Assert.True(effect.CustomNotes.IsAvailable);
        effect.Scale.Value = (int)ScaleType.Chromatic;
        Assert.False(effect.Key.IsAvailable);
        Assert.False(effect.CustomNotes.IsAvailable);
        effect.Scale.Value = (int)ScaleType.Major;
        Assert.True(effect.Key.IsAvailable);

        // Choosing Custom again brings back the picked notes; the last note can't be removed.
        effect.Scale.Value = (int)ScaleType.Custom;
        Assert.Equal(MusicalScale.ScaleMask(ScaleType.HarmonicMinor, 9), effect.ScaleMask);
        effect.CustomNotes.Value = 1 << 2;
        Assert.False(effect.ToggleNote(2));
        Assert.Equal(1 << 2, effect.ScaleMask);
    }

    [Fact]
    public void Amount_transpose_and_reference_change_the_target()
    {
        var (_, none) = Run(_ => 452, 1.2, e => e.Amount.Value = 0);
        Assert.InRange(Cents(DominantFrequency(none.AsSpan(SampleRate / 2), SampleRate), 452), -3, 3);

        var (_, half) = Run(_ => 452, 1.2, e => e.Amount.Value = 50);
        Assert.InRange(Cents(DominantFrequency(half.AsSpan(SampleRate / 2), SampleRate), 452), -27, -20);

        var (transposed, octave) = Run(_ => 452, 1.2, e => e.Transpose.Value = 12);
        Assert.InRange(Cents(DominantFrequency(octave.AsSpan(SampleRate / 2), SampleRate), 880), -3, 3);
        Assert.Equal(81, transposed.Reading.TargetNote);

        var (_, baroque) = Run(_ => 440, 1.2, e => e.Reference.Value = 432);
        Assert.InRange(Cents(DominantFrequency(baroque.AsSpan(SampleRate / 2), SampleRate), 432), -3, 3);
    }

    [Theory]
    [InlineData(110, -12, VoiceShiftMethod.Pulse)]
    [InlineData(210, -12, VoiceShiftMethod.Pulse)]
    [InlineData(210, 7, VoiceShiftMethod.Pulse)]
    [InlineData(110, 12, VoiceShiftMethod.Spectral)]
    [InlineData(210, 7, VoiceShiftMethod.Spectral)]
    public void Transposing_keeps_the_character_of_the_voice(double f0, int transpose, VoiceShiftMethod method)
    {
        // Auto tune shifts with the pitch shifter's voice methods: transposed down an octave it
        // sounds like a deeper voice, not a slowed-down recording, and up like a higher one.
        double ratio = Math.Pow(2, transpose / 12.0);
        var input = SyntheticVoice.Generate(3, t => SyntheticVoice.Speech(t, f0), SyntheticVoice.Vowels);
        var ideal = SyntheticVoice.Generate(3, t => SyntheticVoice.Speech(t, f0) * ratio, SyntheticVoice.Vowels);
        var effect = new AutoTuneEffect();
        effect.Transpose.Value = transpose;
        effect.Amount.Value = 0;
        effect.VoiceMethod.Value = (int)method;
        effect.Prepare(SampleRate, 1);
        var output = (float[])input.Clone();
        ProcessInBlocks(output, 1, 480, block => effect.Process(block.Span));

        double expected = SyntheticVoice.BandShareDb(ideal, 1500, 4000);
        Assert.InRange(SyntheticVoice.BandShareDb(output, 1500, 4000), expected - 3, expected + 3);
        Assert.True(SyntheticVoice.Periodicity(output) > SyntheticVoice.Periodicity(ideal) - 1.5);
        Assert.True(SyntheticVoice.Periodicity(output, 1000) > SyntheticVoice.Periodicity(ideal, 1000) - 1.5);
    }

    [Theory]
    [InlineData(VoiceShiftMethod.Pulse, 6)]
    [InlineData(VoiceShiftMethod.Spectral, 15)] // corrects every frame, from a detector that averages a little
    public void Instant_retune_flattens_vibrato_and_slow_retune_keeps_it(VoiceShiftMethod method, double hardResidual)
    {
        static double ResidualVibrato(float[] output)
        {
            var detector = new PitchDetector(SampleRate, windowSeconds: 0.02, hopSeconds: 0.0025);
            var cents = new List<double>();
            for (int offset = SampleRate / 2; offset < output.Length; offset += 120)
            {
                if (detector.Process(output.AsSpan(offset, 120)) && detector.IsVoiced && offset > SampleRate)
                {
                    cents.Add(Cents(detector.Frequency, 220));
                }
            }

            return (cents.Max() - cents.Min()) / 2;
        }

        // A3 with a ±40 cent, 5 Hz vibrato.
        static double Vibrato(double t) => 220 * Math.Pow(2, 40 / 1200.0 * Math.Sin(2 * Math.PI * 5 * t));

        var (_, hard) = Run(Vibrato, 2, e =>
        {
            e.RetuneSpeed.Value = 0;
            e.VoiceMethod.Value = (int)method;
        });
        var (_, natural) = Run(Vibrato, 2, e =>
        {
            e.RetuneSpeed.Value = 200;
            e.VoiceMethod.Value = (int)method;
        });

        Assert.InRange(ResidualVibrato(hard), 0, hardResidual);
        Assert.InRange(ResidualVibrato(natural), 30, 50);
    }

    [Theory]
    [InlineData(452, 440)]
    [InlineData(428, 440)]
    [InlineData(103, 103.83)]
    public void Spectral_method_pulls_to_the_note_too(double sung, double expected)
    {
        var (effect, output) = Run(_ => sung, 1.2, e => e.VoiceMethod.Value = (int)VoiceShiftMethod.Spectral);
        Assert.InRange(Cents(DominantFrequency(output.AsSpan(SampleRate / 2), SampleRate), expected), -3, 3);
        Assert.Equal(new SpectralVoiceShifter(1, SampleRate).LatencyFrames, effect.LatencyFrames);

        var reading = effect.Reading;
        Assert.True(reading.IsVoiced);
        Assert.InRange(Cents(reading.InputFrequency, sung), -3, 3);
        Assert.Equal((int)Math.Round(MusicalScale.FrequencyToNote(expected)), reading.TargetNote);
    }

    [Fact]
    public void Switching_the_voice_method_while_running_keeps_correcting()
    {
        var effect = new AutoTuneEffect();
        effect.Prepare(SampleRate, 1);
        int pulseLatency = effect.LatencyFrames;
        var first = PitchDetectorTests.Voice(452, SampleRate, SampleRate);
        ProcessInBlocks(first, 1, 480, block => effect.Process(block.Span));

        effect.VoiceMethod.Value = (int)VoiceShiftMethod.Spectral;
        var second = PitchDetectorTests.Voice(452, SampleRate, SampleRate);
        ProcessInBlocks(second, 1, 480, block => effect.Process(block.Span));

        Assert.NotEqual(pulseLatency, effect.LatencyFrames);
        Assert.InRange(Cents(DominantFrequency(first.AsSpan(SampleRate / 4), SampleRate), 440), -3, 3);
        Assert.InRange(Cents(DominantFrequency(second.AsSpan(SampleRate / 4), SampleRate), 440), -3, 3);
    }

    [Fact]
    public void Retune_speed_controls_how_fast_a_new_note_is_reached()
    {
        // Sing A4 + 40 cents, then the correction has to swing from ~0 to -40 cents.
        var (fast, _) = Run(_ => 450.3, 0.12, e => e.RetuneSpeed.Value = 0);
        var (slow, _) = Run(_ => 450.3, 0.12, e => e.RetuneSpeed.Value = 300);

        Assert.Equal(69, fast.Reading.OutputNote, 0.05);
        Assert.InRange(slow.Reading.OutputNote, 69.15, 69.4);
    }

    /// <summary>The pitch of the output every 2.5 ms between two times (in seconds), in cents from <paramref name="reference"/>.</summary>
    private static List<double> PitchTrack(float[] output, double reference, double from, double to)
    {
        var detector = new PitchDetector(SampleRate, windowSeconds: 0.02, hopSeconds: 0.0025);
        var cents = new List<double>();
        for (int offset = 0; offset + 120 <= output.Length && offset < to * SampleRate; offset += 120)
        {
            if (detector.Process(output.AsSpan(offset, 120)) && detector.IsVoiced && offset >= from * SampleRate)
            {
                cents.Add(Cents(detector.Frequency, reference));
            }
        }

        return cents;
    }

    [Theory]
    [InlineData(VoiceShiftMethod.Pulse)]
    [InlineData(VoiceShiftMethod.Spectral)]
    public void Hard_tune_holds_a_wobbly_note_flat_instead_of_flipping(VoiceShiftMethod method)
    {
        // A3 sung 30 cents sharp with a ±35 cent vibrato: at its peaks it is closer to A#3.
        static double Wobbly(double t) => 220 * Math.Pow(2, (30 + 35 * Math.Sin(2 * Math.PI * 5 * t)) / 1200);

        var (effect, output) = Run(Wobbly, 2, e =>
        {
            e.RetuneSpeed.Value = 0;
            e.VoiceMethod.Value = (int)method;
        });

        var cents = PitchTrack(output, 220, 1, 2);
        Assert.InRange(cents.Max() - cents.Min(), 0, method == VoiceShiftMethod.Pulse ? 12 : 30);
        Assert.InRange(cents.Average(), -3, 3);
        Assert.Equal(57, effect.Reading.TargetNote);
    }

    /// <summary>
    /// The length of every cycle of the output's fundamental (from the zero crossings of the output
    /// filtered below 300 Hz), as the time it ends in seconds and its pitch in cents from <paramref name="reference"/>.
    /// </summary>
    private static List<(double End, double Cents)> Cycles(float[] output, double reference)
    {
        var low = (float[])output.Clone();
        var filter = new BiquadFilter(1) { Coefficients = BiquadCoefficients.Design(BiquadType.LowPass, SampleRate, 300, 0.707) };
        filter.Process(low);
        filter.Reset();
        filter.Process(low);

        var cycles = new List<(double, double)>();
        double previous = double.NaN;
        for (int i = 1; i < low.Length; i++)
        {
            if (low[i - 1] < 0 && low[i] >= 0)
            {
                double crossing = i - 1 + low[i - 1] / (low[i - 1] - low[i]);
                if (!double.IsNaN(previous))
                {
                    cycles.Add((crossing / SampleRate, Cents(SampleRate / (crossing - previous), reference)));
                }

                previous = crossing;
            }
        }

        return cycles;
    }

    [Fact]
    public void Hard_tune_moves_to_the_next_note_right_where_the_singer_does()
    {
        // A3 a little sharp, then A#3 a little flat from 1 s on.
        var (effect, output) = Run(t => t < 1 ? 222 : 231, 1.6, e => e.RetuneSpeed.Value = 0);
        var cycles = Cycles(output, 220);

        // Cycle by cycle, the output is exactly on A3 up to the change and exactly on A#3 from a
        // couple of cycles after it (where the grains of the two pulse rates overlap): the note
        // tracker needs a few pulses to be sure of the move, but has seen them before it counts.
        double change = 1 + (double)effect.LatencyFrames / SampleRate;
        var before = cycles.Where(c => c.End > change - 0.1 && c.End < change - 0.006).ToList();
        var after = cycles.Where(c => c.End > change + 0.02 && c.End < change + 0.15).ToList();
        Assert.NotEmpty(before);
        Assert.NotEmpty(after);
        Assert.All(before, c => Assert.InRange(c.Cents, -8, 8));
        Assert.All(after, c => Assert.InRange(c.Cents, 92, 108));
    }

    [Fact]
    public void Humanize_lets_held_notes_keep_their_vibrato_but_still_tunes_them()
    {
        // A3 sung 25 cents flat with a ±30 cent vibrato.
        static double Vibrato(double t) => 220 * Math.Pow(2, (-25 + 30 * Math.Sin(2 * Math.PI * 5.5 * t)) / 1200);

        var (_, straight) = Run(Vibrato, 3, e => e.RetuneSpeed.Value = 0);
        var (_, lively) = Run(Vibrato, 3, e =>
        {
            e.RetuneSpeed.Value = 0;
            e.Humanize.Value = 100;
        });

        var flat = PitchTrack(straight, 220, 1.5, 3);
        var natural = PitchTrack(lively, 220, 1.5, 3);
        Assert.InRange(flat.Max() - flat.Min(), 0, 12);
        Assert.InRange(natural.Max() - natural.Min(), 40, 70);
        Assert.InRange(natural.Average(), -6, 6);
    }

    /// <summary>A tune played from MIDI notes, each <paramref name="noteSeconds"/> long, round and round.</summary>
    private static Func<double, double> Tune(int[] notes, double noteSeconds = 0.3) =>
        t => MusicalScale.NoteToFrequency(notes[(int)(t / noteSeconds) % notes.Length]);

    [Theory]
    [InlineData(new[] { 63, 67, 70, 67, 65, 63, 62, 63, 70, 72, 70, 68, 67, 65, 63, 63 }, 3, ScaleType.Major)] // E-flat major
    [InlineData(new[] { 57, 60, 64, 62, 60, 59, 57, 52, 57, 59, 60, 62, 64, 60, 59, 57 }, 9, ScaleType.NaturalMinor)] // A minor
    public void Listening_to_a_tune_finds_its_key(int[] notes, int root, ScaleType scale)
    {
        var (effect, _) = Run(Tune(notes), AutoTuneEffect.KeyListenSeconds + 1, e => e.StartKeyDetection());

        var status = effect.KeyDetection;
        Assert.False(status.IsListening);
        Assert.Equal(1, status.Progress);
        Assert.Equal((root, scale), (status.Key!.Root, status.Key.Scale));
        Assert.InRange(status.Key.Confidence, 0.3, 1);

        effect.ApplyKey(status.Key);
        Assert.Equal(MusicalScale.ScaleMask(scale, root), effect.ScaleMask);
    }

    [Fact]
    public void Key_detection_stopped_early_uses_what_it_heard_if_it_heard_enough()
    {
        int[] eFlatMajor = [63, 67, 70, 67, 65, 63, 62, 63, 70, 72, 70, 68, 67, 65, 63, 63];
        var (tooShort, _) = Run(Tune(eFlatMajor), 2, e => e.StartKeyDetection());
        Assert.True(tooShort.KeyDetection.IsListening);
        Assert.Null(tooShort.StopKeyDetection());
        Assert.False(tooShort.KeyDetection.IsListening);

        var (enough, _) = Run(Tune(eFlatMajor), 5, e => e.StartKeyDetection());
        var key = enough.StopKeyDetection();
        Assert.Equal((3, ScaleType.Major), (key!.Root, key.Scale));
        Assert.Equal(key, enough.KeyDetection.Key);
    }

    private static void Harmonies(AutoTuneEffect effect, HarmonyInterval first, HarmonyInterval second)
    {
        effect.Key.Value = 9;
        effect.Scale.Value = (int)ScaleType.NaturalMinor;
        effect.RetuneSpeed.Value = 0;
        effect.Harmony.Value = (int)first;
        effect.SecondHarmony.Value = (int)second;
        effect.HarmonyLevel.Value = -6;
    }

    [Fact]
    public void Harmony_voices_sing_the_notes_of_the_scale_and_follow_the_melody()
    {
        // In A minor: A3 (a third above is C4, a fifth E4), then C4 (E4 and G4).
        var (effect, output) = Run(t => t < 1.5 ? 222 : 263, 3, e => Harmonies(e, HarmonyInterval.ThirdAbove, HarmonyInterval.FifthAbove));

        var first = output.AsSpan((int)(0.5 * SampleRate), SampleRate);
        double lead = ToneAmplitude(first, 220, SampleRate);
        Assert.InRange(ToneAmplitude(first, 261.63, SampleRate) / lead, 0.3, 0.75);
        Assert.InRange(ToneAmplitude(first, 329.63, SampleRate) / lead, 0.3, 0.75);
        Assert.InRange(ToneAmplitude(first, 311.13, SampleRate) / lead, 0, 0.05); // not the minor third D#4

        var second = output.AsSpan(2 * SampleRate, SampleRate);
        lead = ToneAmplitude(second, 261.63, SampleRate);
        Assert.InRange(ToneAmplitude(second, 329.63, SampleRate) / lead, 0.3, 0.75);
        Assert.InRange(ToneAmplitude(second, 392.00, SampleRate) / lead, 0.3, 0.75);

        var reading = effect.Reading;
        Assert.Equal((60, 64, 67), (reading.TargetNote, reading.HarmonyNote, reading.SecondHarmonyNote));
    }

    [Fact]
    public void Harmony_voices_only_sing_where_there_is_a_voice()
    {
        // Breath and consonants (here noise) are not doubled: the output is the same as without harmonies.
        var random = new Random(3);
        var noise = new float[SampleRate];
        for (int i = 0; i < noise.Length; i++)
        {
            noise[i] = (float)(0.1 * (random.NextDouble() * 2 - 1));
        }

        float[] Through(bool harmonies)
        {
            var effect = new AutoTuneEffect();
            if (harmonies)
            {
                Harmonies(effect, HarmonyInterval.ThirdAbove, HarmonyInterval.OctaveBelow);
            }

            effect.Prepare(SampleRate, 1);
            var signal = (float[])noise.Clone();
            ProcessInBlocks(signal, 1, 480, block => effect.Process(block.Span));
            return signal;
        }

        Assert.Equal(Through(harmonies: false), Through(harmonies: true));
    }

    [Fact]
    public void Two_harmony_voices_sit_left_and_right_in_stereo()
    {
        var (_, output) = Run(_ => 222, 2, e => Harmonies(e, HarmonyInterval.ThirdAbove, HarmonyInterval.FifthAbove), channels: 2);

        var left = Channel(output, 2, 0).AsSpan(SampleRate);
        var right = Channel(output, 2, 1).AsSpan(SampleRate);
        Assert.Equal(ToneAmplitude(left, 220, SampleRate), ToneAmplitude(right, 220, SampleRate), 0.001);
        Assert.True(ToneAmplitude(left, 261.63, SampleRate) > 1.5 * ToneAmplitude(right, 261.63, SampleRate));
        Assert.True(ToneAmplitude(right, 329.63, SampleRate) > 1.5 * ToneAmplitude(left, 329.63, SampleRate));
    }

    [Fact]
    public void Silence_and_noise_pass_without_correction()
    {
        var effect = new AutoTuneEffect();
        effect.Prepare(SampleRate, 1);
        var random = new Random(4);
        var noise = Enumerable.Range(0, SampleRate).Select(_ => (float)(random.NextDouble() - 0.5) * 0.2f).ToArray();
        double inputLevel = Rms(noise);
        ProcessInBlocks(noise, 1, 480, block => effect.Process(block.Span));

        var reading = effect.Reading;
        Assert.False(reading.IsVoiced);
        Assert.True(double.IsNaN(reading.InputNote));
        Assert.Equal(1, Rms(noise.AsSpan(4800)) / inputLevel, 0.05);
    }

    [Fact]
    public void Works_on_stereo_input()
    {
        var (effect, output) = Run(_ => 452, 1.2, channels: 2);
        var left = Channel(output, 2, 0);
        var right = Channel(output, 2, 1);
        Assert.InRange(Cents(DominantFrequency(left.AsSpan(SampleRate / 2), SampleRate), 440), -3, 3);
        Assert.Equal(left, right);
        Assert.True(effect.Reading.IsVoiced);
    }

    [Fact]
    public void Reading_sequence_advances_while_processing()
    {
        var effect = new AutoTuneEffect();
        Assert.Equal(0, effect.Reading.Sequence);
        effect.Prepare(SampleRate, 1);
        effect.Process(new float[480]);
        effect.Process(new float[480]);
        Assert.Equal(2, effect.Reading.Sequence);
        Assert.Equal(effect.GetParameter("reference").Value, effect.Reading.ReferenceA4);
    }

    [Fact]
    public async Task Reading_is_never_torn_while_the_audio_thread_writes()
    {
        var effect = new AutoTuneEffect();
        effect.Prepare(SampleRate, 1);
        var block = PitchDetectorTests.Voice(330, SampleRate, 480);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var writer = Task.Run(() =>
        {
            while (!cancellation.IsCancellationRequested)
            {
                effect.Process((float[])block.Clone());
            }
        }, TestContext.Current.CancellationToken);

        while (!cancellation.IsCancellationRequested)
        {
            var reading = effect.Reading;

            // Voiced readings always carry a consistent set of values.
            if (reading.IsVoiced)
            {
                Assert.False(double.IsNaN(reading.InputNote));
                Assert.True(reading.InputFrequency > 0);
            }
            else
            {
                Assert.True(double.IsNaN(reading.InputNote));
            }
        }

        await writer;
    }
}
