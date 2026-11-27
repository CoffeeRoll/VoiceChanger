using System.Globalization;
using VoiceChanger.Core.Dsp;

namespace VoiceChanger.Core.Effects;

/// <summary>What the auto-tune heard and what it is producing, for display.</summary>
/// <param name="Sequence">Increases with every processed block; stops changing while the effect is not running.</param>
/// <param name="IsVoiced">Whether a pitched sound (a sung or spoken vowel) is present.</param>
/// <param name="InputFrequency">Detected pitch in Hz.</param>
/// <param name="InputNote">Detected pitch as a fractional MIDI note (69 = A4).</param>
/// <param name="TargetNote">The note being corrected to, including the transpose.</param>
/// <param name="OutputNote">The pitch currently produced, as a fractional MIDI note.</param>
/// <param name="ReferenceA4">Tuning reference in Hz.</param>
/// <param name="HarmonyNote">The note the first harmony voice sings, or 0 when it is off or silent.</param>
/// <param name="SecondHarmonyNote">The note the second harmony voice sings, or 0 when it is off or silent.</param>
public readonly record struct AutoTuneReading(
    long Sequence,
    bool IsVoiced,
    double InputFrequency,
    double InputNote,
    int TargetNote,
    double OutputNote,
    double ReferenceA4,
    int HarmonyNote = 0,
    int SecondHarmonyNote = 0);

/// <summary>What listening for the key of a song has found so far (see <see cref="AutoTuneEffect.StartKeyDetection"/>).</summary>
/// <param name="IsListening">Whether it is still listening.</param>
/// <param name="Progress">How much of the singing it listens to has been heard, from 0 to 1.</param>
/// <param name="Key">The key it settled on, once it has.</param>
public readonly record struct KeyDetectionStatus(bool IsListening, double Progress, DetectedKey? Key);

/// <summary>
/// Pitch correction: bends the voice to the nearest note of a key and scale. A fast retune speed
/// gives the hard, robotic "auto-tune" sound; a slower one corrects gently and keeps natural vibrato,
/// and <see cref="Humanize"/> keeps the vibrato of held notes while new ones are still pulled in fast.
/// <para>
/// The note being sung is decided by a <see cref="NoteTracker"/>: it changes only once the voice has
/// clearly moved to another note, and then from the pulse where the move began, which the tracker has
/// seen before that pulse is corrected (the shifters report every measurement as they make it).
/// Listening for a while works out the key of the song (<see cref="StartKeyDetection"/>).
/// </para>
/// <para>
/// Up to two harmony voices sing along: the voice shifted once more, to the note of the scale a
/// third, a fifth or another interval from the corrected melody note, so that they follow the key.
/// They are heard only where there is a voice to harmonise, so consonants and breaths aren't doubled.
/// </para>
/// <para>
/// It runs on the voice methods of the pitch shifter (<see cref="VoiceShifterSet"/>), so
/// transposing keeps the character (formants) of the voice. The pulse method
/// (<see cref="PsolaPitchShifter"/>) measures the period of every glottal pulse it moves and
/// corrects each pulse from its own period, so corrections land exactly on time and a hard tune
/// comes out exactly on the note. The spectral method (<see cref="SpectralVoiceShifter"/>) corrects
/// every few milliseconds from a pitch detector lined up with what it is shifting.
/// </para>
/// </summary>
public sealed class AutoTuneEffect : AudioEffect
{
    public const string Type = "auto-tune";

    /// <summary>C major: the custom scale starts from these notes until others are picked.</summary>
    public const int DefaultCustomNotes = 0b1010_1011_0101;

    /// <summary>Seconds of singing that key detection listens to.</summary>
    public const double KeyListenSeconds = 8;

    /// <summary>Seconds of singing key detection needs before it can be stopped early with a result.</summary>
    public const double KeyMinimumSeconds = 3;

    /// <summary>How much slower than the retune speed a held note is corrected at full <see cref="Humanize"/>.</summary>
    private const double HumanizeSeconds = 0.4;

    /// <summary>How long a note is held before humanize has its full effect.</summary>
    private const double HumanizeRampSeconds = 0.15;

    /// <summary>Harmony voices fade in and out over about this long as the voice starts and stops.</summary>
    private const double HarmonyFadeSeconds = 0.006;

    /// <summary>In stereo, two harmony voices sit this far left and right (−1 to 1).</summary>
    private const double HarmonyPan = 0.4;

    /// <summary>Audio is processed in pieces of at most this many frames when harmony voices need a copy of it.</summary>
    private const int ChunkFrames = 1024;

    private const double HoldSeconds = NoteTracker.HoldSeconds;
    private const double ReleaseSeconds = 0.05;
    private const int DisplayPeriods = 4;

    private readonly double[] _recentPeriods = new double[DisplayPeriods];
    private readonly KeyFinder _keyFinder = new();
    private VoiceShifterSet? _voices;
    private NoteTracker? _notes;
    private HarmonyVoice[] _harmonies = [];
    private float[] _dry = [];
    private float[] _wet = [];
    private long _leadFrames;
    private bool _harmonyOn;
    private double _harmonyGain;
    private double _harmonyTarget;

    // Key detection: started and stopped on the UI thread, fed on the audio thread.
    private int _keyGeneration;
    private int _keyFinderGeneration;
    private volatile bool _keyListening;
    private double _keyProgress;
    private DetectedKey? _detectedKey;

    // Settings, refreshed in OnParametersChanged.
    private int _mask = 0xFFF;
    private double _retuneSeconds;
    private double _amount = 1;
    private double _humanize;
    private int _transpose;
    private double _reference = 440;

    // Audio thread state, updated for every grain.
    private int? _target;
    private double _inputNote;
    private double _tuning;
    private double _applied;
    private double _noteSeconds;
    private double _timeConstant;
    private double _unvoicedSeconds = HoldSeconds;
    private double _lastGrainTime = double.NaN;
    private bool _voiced;
    private int _recentWrite;
    private int _recentCount;
    private long _sequence;

    // Seqlock-protected reading for the UI thread.
    private int _readingVersion;
    private AutoTuneReading _reading = new(0, false, 0, double.NaN, 0, double.NaN, 440);

    public AutoTuneEffect()
        : base(Type, "Auto Tune")
    {
        Key = AddParameter(EffectParameter.Choice(
            "key", "Key", MusicalScale.NoteNames,
            description: "Root note of the song's key."));
        Scale = AddParameter(EffectParameter.Choice(
            "scale", "Scale", MusicalScale.ScaleNames,
            description: "Notes the voice is pulled to. Chromatic allows all twelve notes and works with any song. Custom uses the notes you pick."));

        // Chromatic and custom scales don't depend on a key.
        Key.AvailableWhen(() => (ScaleType)Scale.IntValue is not (ScaleType.Chromatic or ScaleType.Custom));
        CustomNotes = AddParameter(EffectParameter.Integer(
            "notes", "Custom notes", 1, 0xFFF, DefaultCustomNotes,
            formatter: v => MusicalScale.FormatNotes((int)MathF.Round(v)),
            description: "The notes of the custom scale (one bit per note, C first).")
            .AvailableWhen(() => (ScaleType)Scale.IntValue == ScaleType.Custom));
        RetuneSpeed = AddParameter(EffectParameter.Continuous(
            "retune", "Retune speed", 0, 400, 20, "ms", decimals: 0,
            formatter: v => v <= 0 ? "Instant" : v.ToString("0", CultureInfo.CurrentCulture) + " ms",
            description: "How quickly the pitch is pulled to the note. Instant gives the robotic hard-tune sound; slower keeps natural slides and vibrato."));
        Amount = AddParameter(EffectParameter.Continuous(
            "amount", "Correction", 0, 100, 100, "%", decimals: 0,
            description: "How much of the distance to the note is corrected."));
        Humanize = AddParameter(EffectParameter.Continuous(
            "humanize", "Humanize", 0, 100, 0, "%", decimals: 0,
            description: "Lets notes you hold keep their natural movement, like vibrato, while each new note is still pulled in at the retune speed. 0 % holds every note dead straight."));
        Transpose = AddParameter(EffectParameter.Integer(
            "transpose", "Transpose", -12, 12, 0, "st",
            formatter: v => MusicalScale.FormatInterval((int)MathF.Round(v)),
            description: "Moves the corrected notes up or down. Your voice keeps its character, like with the pitch shifter's Preserve formants."));
        VoiceMethod = AddParameter(VoiceShifterSet.CreateParameter());
        Reference = AddParameter(EffectParameter.Integer(
            "reference", "Tuning (A4)", 430, 450, 440, "Hz",
            formatter: v => v.ToString("0", CultureInfo.CurrentCulture) + " Hz",
            description: "Frequency of the A above middle C. Leave at 440 Hz unless the music is tuned differently."));
        Harmony = AddParameter(EffectParameter.Choice(
            "harmony", "Harmony", MusicalScale.HarmonyNames,
            description: "A second voice that sings along with you, a third, a fifth or another interval away, on the notes of the scale. Set the key and scale (or press Detect key) so that it follows the song."));
        SecondHarmony = AddParameter(EffectParameter.Choice(
            "harmony2", "Second harmony", MusicalScale.HarmonyNames,
            description: "Another harmony voice, for a chord of three voices: with a third above as the first, a fifth above here, say."));
        HarmonyLevel = AddParameter(EffectParameter.Continuous(
            "harmonyLevel", "Harmony level", -24, 0, -6, "dB", decimals: 1,
            formatter: v => v.ToString("0.0", CultureInfo.CurrentCulture) + " dB",
            description: "How loud the harmony voices are next to yours.")
            .AvailableWhen(() => Harmony.IntValue != 0 || SecondHarmony.IntValue != 0));

        // Styles only touch the correction behaviour and keep the chosen key and scale. Hard tune is
        // the robotic, stepping sound of so much pop and hip hop.
        AddPartialPreset("Pop", ("retune", 20), ("amount", 100), ("humanize", 0), ("transpose", 0));
        AddPartialPreset("Hard tune", ("retune", 0), ("amount", 100), ("humanize", 0), ("transpose", 0));
        AddPartialPreset("Natural", ("retune", 40), ("amount", 100), ("humanize", 60), ("transpose", 0));
        AddPartialPreset("Subtle", ("retune", 150), ("amount", 70), ("humanize", 30), ("transpose", 0));
    }

    public EffectParameter Key { get; }

    public EffectParameter Scale { get; }

    /// <summary>Notes of the custom scale as a bit mask (bit 0 = C). Used while <see cref="Scale"/> is <see cref="ScaleType.Custom"/>.</summary>
    public EffectParameter CustomNotes { get; }

    public EffectParameter RetuneSpeed { get; }

    public EffectParameter Amount { get; }

    /// <summary>How much held notes keep their natural movement, from 0 to 100 %.</summary>
    public EffectParameter Humanize { get; }

    public EffectParameter Transpose { get; }

    /// <summary>How the voice is shifted (a <see cref="VoiceShiftMethod"/>).</summary>
    public EffectParameter VoiceMethod { get; }

    public EffectParameter Reference { get; }

    /// <summary>The first harmony voice (a <see cref="HarmonyInterval"/>).</summary>
    public EffectParameter Harmony { get; }

    /// <summary>The second harmony voice (a <see cref="HarmonyInterval"/>).</summary>
    public EffectParameter SecondHarmony { get; }

    /// <summary>Level of the harmony voices next to the lead, in dB.</summary>
    public EffectParameter HarmonyLevel { get; }

    /// <summary>Pitch classes of the selected key and scale, or the custom notes (bit 0 = C).</summary>
    public int ScaleMask => (ScaleType)Scale.IntValue == ScaleType.Custom
        ? CustomNotes.IntValue & 0xFFF
        : MusicalScale.ScaleMask((ScaleType)Scale.IntValue, Key.IntValue);

    /// <summary>
    /// Adds a note to the allowed notes or removes it. A preset scale becomes a custom scale with the
    /// same notes first, so picking notes always starts from what is selected. The last note can't be
    /// removed. Returns whether anything changed.
    /// </summary>
    public bool ToggleNote(int pitchClass)
    {
        int mask = ScaleMask ^ (1 << MusicalScale.PitchClass(pitchClass));
        if (mask == 0)
        {
            return false;
        }

        CustomNotes.Value = mask;
        Scale.Value = (int)ScaleType.Custom;
        return true;
    }

    public override int LatencyFrames => _voices?[(VoiceShiftMethod)VoiceMethod.IntValue].LatencyFrames ?? 0;

    /// <summary>What key detection has found so far. Safe to call from any thread.</summary>
    public KeyDetectionStatus KeyDetection =>
        new(_keyListening, Math.Clamp(Volatile.Read(ref _keyProgress), 0, 1), Volatile.Read(ref _detectedKey));

    /// <summary>
    /// Starts listening for the key of the song: after <see cref="KeyListenSeconds"/> of singing,
    /// <see cref="KeyDetection"/> has the key. Any thread; it listens while the effect runs.
    /// </summary>
    public void StartKeyDetection()
    {
        Volatile.Write(ref _detectedKey, null);
        Volatile.Write(ref _keyProgress, 0);
        Interlocked.Increment(ref _keyGeneration);
        _keyListening = true;
    }

    /// <summary>
    /// Stops listening. With at least <see cref="KeyMinimumSeconds"/> of singing heard, settles on
    /// a key from that and returns it; otherwise returns null. Any thread.
    /// </summary>
    public DetectedKey? StopKeyDetection()
    {
        if (!_keyListening)
        {
            return Volatile.Read(ref _detectedKey);
        }

        _keyListening = false;
        if (Volatile.Read(ref _keyProgress) * KeyListenSeconds < KeyMinimumSeconds)
        {
            return null;
        }

        // The audio thread may still add to the histogram while it is copied: a stretch more or less
        // makes no difference to the key.
        var key = KeyFinder.Estimate(_keyFinder.Histogram.ToArray());
        Volatile.Write(ref _detectedKey, key);
        return key;
    }

    /// <summary>Sets <see cref="Key"/> and <see cref="Scale"/> to a key (major or minor).</summary>
    public void ApplyKey(DetectedKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Key.Value = key.Root;
        Scale.Value = (int)key.Scale;
    }

    /// <summary>The most recent analysis. Safe to call from any thread.</summary>
    public AutoTuneReading Reading
    {
        get
        {
            var spinner = default(SpinWait);
            while (true)
            {
                int before = Volatile.Read(ref _readingVersion);
                if ((before & 1) == 0)
                {
                    var reading = _reading;
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref _readingVersion) == before)
                    {
                        return reading;
                    }
                }

                spinner.SpinOnce();
            }
        }
    }

    protected override void OnPrepare()
    {
        _notes = new NoteTracker(SampleRate);
        _voices = new VoiceShifterSet(Channels, SampleRate, Correct, Observe);
        _harmonies = [new HarmonyVoice(this), new HarmonyVoice(this)];
        _dry = new float[ChunkFrames * Channels];
        _wet = new float[ChunkFrames * Channels];
    }

    protected override void OnParametersChanged()
    {
        int mask = ScaleMask;
        if (mask != _mask)
        {
            _target = null;
            _mask = mask;
        }

        _notes!.Mask = mask;
        var method = (VoiceShiftMethod)VoiceMethod.IntValue;
        if (_voices!.Select(method))
        {
            // The new shifter keeps its own time, from zero, and the harmonies start again with it.
            _lastGrainTime = double.NaN;
            _notes.Reset();
            _leadFrames = 0;
            foreach (var harmony in _harmonies)
            {
                harmony.Shifters.Select(method);
                harmony.Restart(0);
            }
        }

        // A harmony voice that comes on starts afresh, on the melody's time from now.
        UpdateHarmony(_harmonies[0], (HarmonyInterval)Harmony.IntValue);
        UpdateHarmony(_harmonies[1], (HarmonyInterval)SecondHarmony.IntValue);
        int active = (_harmonies[0].IsOn ? 1 : 0) + (_harmonies[1].IsOn ? 1 : 0);
        _harmonyOn = active > 0;
        for (int i = 0, n = 0; i < _harmonies.Length; i++)
        {
            if (_harmonies[i].IsOn)
            {
                _harmonies[i].SetPan(Channels > 1 && active > 1 ? (n++ == 0 ? -HarmonyPan : HarmonyPan) : 0);
            }
        }

        _harmonyTarget = Math.Pow(10, HarmonyLevel.Value / 20);

        _retuneSeconds = RetuneSpeed.Value / 1000.0;
        _amount = Amount.Value / 100.0;
        _humanize = Humanize.Value / 100.0;
        _transpose = Transpose.IntValue;
        _reference = Reference.Value;
        _notes.Reference = _reference;
    }

    protected override void OnReset()
    {
        _voices?.Reset();
        _notes?.Reset();
        _leadFrames = 0;
        foreach (var harmony in _harmonies)
        {
            harmony.Restart(0);
        }

        _harmonyGain = _harmonyTarget;
        _target = null;
        _tuning = 0;
        _applied = _transpose;
        _noteSeconds = 0;
        _unvoicedSeconds = HoldSeconds;
        _lastGrainTime = double.NaN;
        _voiced = false;
        _recentCount = 0;
    }

    protected override void ProcessCore(Span<float> interleaved)
    {
        if (!_harmonyOn)
        {
            _voices!.Current.Process(interleaved);
            _leadFrames += interleaved.Length / Channels;
            Publish();
            return;
        }

        // The harmony voices shift copies of the input, to add to the corrected melody.
        int latency = LatencyFrames;
        for (int start = 0; start < interleaved.Length; start += _dry.Length)
        {
            var block = interleaved.Slice(start, Math.Min(_dry.Length, interleaved.Length - start));
            var dry = _dry.AsSpan(0, block.Length);
            block.CopyTo(dry);
            _voices!.Current.Process(block);

            double from = _harmonyGain;
            _harmonyGain = _harmonyTarget;
            foreach (var harmony in _harmonies)
            {
                if (harmony.IsOn)
                {
                    harmony.AddTo(block, dry, _wet, latency, from, _harmonyTarget);
                }
            }

            _leadFrames += block.Length / Channels;
        }

        Publish();
    }

    private void UpdateHarmony(HarmonyVoice harmony, HarmonyInterval interval)
    {
        if (interval != HarmonyInterval.Off && !harmony.IsOn)
        {
            harmony.Shifters.Select((VoiceShiftMethod)VoiceMethod.IntValue);
            harmony.Restart(_leadFrames);
        }

        harmony.Interval = interval;
    }

    /// <summary>Every measurement of the voice goes to the note tracker (often well before it is corrected) and to key detection.</summary>
    private void Observe(double period, double time)
    {
        _notes!.Observe(period, time);
        if (!_keyListening || period <= 0)
        {
            return;
        }

        int generation = Volatile.Read(ref _keyGeneration);
        if (generation != _keyFinderGeneration)
        {
            _keyFinder.Reset();
            _keyFinderGeneration = generation;
        }

        _keyFinder.Add(_notes.LastNote, period / SampleRate);
        double progress = _keyFinder.VoicedSeconds / KeyListenSeconds;
        Volatile.Write(ref _keyProgress, progress);
        if (progress >= 1)
        {
            Volatile.Write(ref _detectedKey, _keyFinder.Estimate());
            _keyListening = false;
        }
    }

    /// <summary>Chooses the pitch from here on: for one pulse of the voice (or a slice of unvoiced audio), or one frame.</summary>
    private double Correct(double period, double time)
    {
        double seconds = double.IsNaN(_lastGrainTime) ? 0 : Math.Max(0, time - _lastGrainTime) / SampleRate;
        _lastGrainTime = time;
        _voiced = period > 0;
        if (_voiced)
        {
            _inputNote = MusicalScale.FrequencyToNote(SampleRate / period, _reference);

            // The note the voice is on there, as the note tracker saw it, measuring ahead.
            int target = _notes!.NoteAt(time) ?? MusicalScale.Nearest(_inputNote, _mask);
            _noteSeconds = target == _target ? _noteSeconds + seconds : 0;
            _target = target;
            _tuning = target - _inputNote;
            _unvoicedSeconds = 0;
            _recentPeriods[_recentWrite] = period;
            _recentWrite = (_recentWrite + 1) % DisplayPeriods;
            _recentCount = Math.Min(_recentCount + 1, DisplayPeriods);
        }
        else
        {
            // Bridge short gaps (consonants); after that, let go of the correction gently.
            _unvoicedSeconds += seconds;
            _recentCount = 0;
            if (_unvoicedSeconds > HoldSeconds)
            {
                _tuning = 0;
                _target = null;
            }
        }

        double desired = _transpose + _amount * _tuning;

        // A new note is pulled in at the retune speed; one held for a while more slowly with humanize,
        // so that its vibrato comes through.
        double held = Math.Min(1, _noteSeconds / HumanizeRampSeconds);
        double retune = _retuneSeconds + _humanize * HumanizeSeconds * held;
        double timeConstant = _unvoicedSeconds > HoldSeconds ? Math.Max(retune, ReleaseSeconds) : retune;
        _timeConstant = retune;
        double step = timeConstant <= 0 ? 1 : 1 - Math.Exp(-seconds / timeConstant);
        _applied += (desired - _applied) * step;
        return Math.Pow(2, _applied / 12);
    }

    private void Publish()
    {
        // The display shows the pitch averaged over the last few pulses.
        bool voiced = _voiced && _recentCount > 0;
        double period = 0;
        for (int i = 0; i < _recentCount; i++)
        {
            period += _recentPeriods[(_recentWrite - 1 - i + DisplayPeriods) % DisplayPeriods];
        }

        double frequency = voiced ? SampleRate * _recentCount / period : 0;
        var reading = new AutoTuneReading(
            Sequence: ++_sequence,
            IsVoiced: voiced,
            InputFrequency: frequency,
            InputNote: voiced ? MusicalScale.FrequencyToNote(frequency, _reference) : double.NaN,
            TargetNote: voiced && _target is int target ? target + _transpose : 0,
            OutputNote: voiced ? _inputNote + _applied : double.NaN,
            ReferenceA4: _reference,
            HarmonyNote: voiced && _harmonyOn ? _harmonies[0].Note : 0,
            SecondHarmonyNote: voiced && _harmonyOn ? _harmonies[1].Note : 0);

        Interlocked.Increment(ref _readingVersion);
        _reading = reading;
        Interlocked.Increment(ref _readingVersion);
    }

    /// <summary>
    /// A harmony voice: a copy of the singing shifted to the note of the scale at an interval from the
    /// corrected melody note (which the melody's note tracker knows), corrected as fast as the melody.
    /// It is heard only while its grains are voiced, fading in and out, so consonants and breaths
    /// are not doubled.
    /// </summary>
    private sealed class HarmonyVoice
    {
        private const int MaxSwitches = 64;

        private readonly AutoTuneEffect _owner;
        private readonly double[] _switchTimes = new double[MaxSwitches];
        private readonly bool[] _switchVoiced = new bool[MaxSwitches];
        private readonly double[] _pan = [1, 1];
        private int _switchFirst;
        private int _switchCount;
        private bool _lastVoiced;
        private double _applied;
        private double _lastTime = double.NaN;
        private double _unvoicedSeconds = HoldSeconds;
        private double _gate;
        private long _frames;
        private long _offset;

        public HarmonyVoice(AutoTuneEffect owner)
        {
            _owner = owner;
            Shifters = new VoiceShifterSet(owner.Channels, owner.SampleRate, Correct);
        }

        public VoiceShifterSet Shifters { get; }

        public HarmonyInterval Interval { get; set; }

        public bool IsOn => Interval != HarmonyInterval.Off;

        /// <summary>The note it sings (with the transpose), or 0 while it is silent.</summary>
        public int Note { get; private set; }

        /// <summary>Starts afresh, with the melody <paramref name="leadFrames"/> frames into its own time.</summary>
        public void Restart(long leadFrames)
        {
            Shifters.Current.Reset();
            _offset = leadFrames;
            _frames = 0;
            _switchCount = 0;
            _lastVoiced = false;
            _lastTime = double.NaN;
            _unvoicedSeconds = HoldSeconds;
            _gate = 0;
            Note = 0;
        }

        /// <summary>Where it sits in stereo, from −1 (left) to 1 (right), at the same loudness.</summary>
        public void SetPan(double pan)
        {
            double angle = (pan + 1) * Math.PI / 4;
            _pan[0] = Math.Sqrt(2) * Math.Cos(angle);
            _pan[1] = Math.Sqrt(2) * Math.Sin(angle);
        }

        /// <summary>Shifts a copy of <paramref name="dry"/> and adds it to <paramref name="output"/>, at a level going from one value to another.</summary>
        public void AddTo(Span<float> output, ReadOnlySpan<float> dry, float[] scratch, int latency, double fromLevel, double toLevel)
        {
            int channels = _owner.Channels;
            var wet = scratch.AsSpan(0, dry.Length);
            dry.CopyTo(wet);
            Shifters.Current.Process(wet);

            int frames = dry.Length / channels;
            double fade = 1 - Math.Exp(-1 / (HarmonyFadeSeconds * _owner.SampleRate));
            for (int f = 0; f < frames; f++)
            {
                // What comes out now was laid down at this position, a latency ago.
                bool voiced = IsVoicedAt(_frames + f - latency);
                _gate += ((voiced ? 1 : 0) - _gate) * fade;
                double gain = _gate * (fromLevel + (toLevel - fromLevel) * (f + 1) / frames);
                for (int ch = 0; ch < channels; ch++)
                {
                    int i = f * channels + ch;
                    output[i] += (float)(wet[i] * gain * _pan[Math.Min(ch, 1)]);
                }
            }

            _frames += frames;
        }

        private double Correct(double period, double time)
        {
            var owner = _owner;
            double seconds = double.IsNaN(_lastTime) ? 0 : Math.Max(0, time - _lastTime) / owner.SampleRate;
            _lastTime = time;
            bool voiced = period > 0;
            if (voiced != _lastVoiced || _switchCount == 0)
            {
                RecordSwitch(time, voiced);
            }

            if (!voiced)
            {
                _unvoicedSeconds += seconds;
                if (_unvoicedSeconds > HoldSeconds)
                {
                    Note = 0;
                }

                return Math.Pow(2, _applied / 12);
            }

            // The melody note there, as the melody's note tracker saw it; the harmony note against it.
            double input = MusicalScale.FrequencyToNote(owner.SampleRate / period, owner._reference);
            int melody = owner._notes!.NoteAt(time + _offset, commit: false) ?? MusicalScale.Nearest(input, owner._mask);
            int note = MusicalScale.HarmonyNote(melody, owner._mask, Interval);
            Note = note + owner._transpose;

            // The melody's correction, moved by the interval; a voice that starts lands on its note.
            double desired = owner._transpose + owner._amount * (melody - input) + (note - melody);
            double timeConstant = owner._timeConstant;
            double step = _unvoicedSeconds > HoldSeconds || timeConstant <= 0 ? 1 : 1 - Math.Exp(-seconds / timeConstant);
            _applied += (desired - _applied) * step;
            _unvoicedSeconds = 0;
            return Math.Pow(2, _applied / 12);
        }

        private void RecordSwitch(double time, bool voiced)
        {
            if (_switchCount == MaxSwitches)
            {
                _switchFirst = (_switchFirst + 1) % MaxSwitches;
                _switchCount--;
            }

            int index = (_switchFirst + _switchCount) % MaxSwitches;
            _switchTimes[index] = time;
            _switchVoiced[index] = voiced;
            _switchCount++;
            _lastVoiced = voiced;
        }

        /// <summary>Whether the grains at a position (which only moves on) are voiced.</summary>
        private bool IsVoicedAt(double position)
        {
            while (_switchCount > 1 && _switchTimes[(_switchFirst + 1) % MaxSwitches] <= position)
            {
                _switchFirst = (_switchFirst + 1) % MaxSwitches;
                _switchCount--;
            }

            return _switchCount > 0 && _switchTimes[_switchFirst] <= position && _switchVoiced[_switchFirst];
        }
    }
}
