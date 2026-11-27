using VoiceChanger.Core.Audio;
using VoiceChanger.Core.Dsp;
using VoiceChanger.Core.Effects;
using VoiceChanger.Core.Graph;

namespace VoiceChanger.Core.Tests;

/// <summary>
/// Processing audio must not allocate: whatever it leaves behind makes the garbage collector run
/// sooner, and a collection pauses every thread of the app, the audio thread too, which can be
/// heard as a dropout. Everything is allocated when an effect or a graph is set up.
/// </summary>
public class AllocationTests
{
    private const int Rate = 48000;
    private const int Block = 480;

    /// <summary>A voice-like tone gliding between 170 and 230 Hz, the same in every channel.</summary>
    private static float[] Voice(double seconds, int channels = 1)
    {
        var voice = new float[(int)(seconds * Rate) * channels];
        double phase = 0;
        for (int i = 0; i < voice.Length / channels; i++)
        {
            phase += 2 * Math.PI * (200 + 30 * Math.Sin(2 * Math.PI * 0.5 * i / Rate)) / Rate;
            double value = 0;
            for (int h = 1; h <= 10; h++)
            {
                value += Math.Sin(h * phase) / h;
            }

            for (int ch = 0; ch < channels; ch++)
            {
                voice[i * channels + ch] = (float)(0.2 * value);
            }
        }

        return voice;
    }

    /// <summary>Bytes allocated on this thread by the processing of the last <paramref name="measured"/> blocks, after the first ones warmed up.</summary>
    private static long AllocatedWhile(int blocks, int measured, Action<int> processBlock)
    {
        for (int b = 0; b < blocks - measured; b++)
        {
            processBlock(b);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int b = blocks - measured; b < blocks; b++)
        {
            processBlock(b);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    public static TheoryData<string> Effects()
    {
        var names = new TheoryData<string>();
        foreach (var descriptor in EffectRegistry.CreateDefault().Descriptors)
        {
            names.Add(descriptor.TypeId);
        }

        names.Add("auto-tune with harmonies");
        names.Add("auto-tune spectral with harmony");
        names.Add("auto-tune detecting the key");
        return names;
    }

    private static AudioEffect Create(string name)
    {
        switch (name)
        {
            case "auto-tune with harmonies":
                return new AutoTuneEffect
                {
                    RetuneSpeed = { Value = 0 },
                    Harmony = { Value = (int)HarmonyInterval.ThirdAbove },
                    SecondHarmony = { Value = (int)HarmonyInterval.FifthAbove },
                };
            case "auto-tune spectral with harmony":
                return new AutoTuneEffect
                {
                    VoiceMethod = { Value = (int)VoiceShiftMethod.Spectral },
                    Harmony = { Value = (int)HarmonyInterval.OctaveBelow },
                };
            case "auto-tune detecting the key":
                var autoTune = new AutoTuneEffect();
                autoTune.StartKeyDetection();
                return autoTune;
            default:
                return EffectRegistry.CreateDefault().Create(name)!;
        }
    }

    [Theory]
    [MemberData(nameof(Effects))]
    public void Effects_process_without_allocating(string name)
    {
        foreach (int channels in new[] { 1, 2 })
        {
            var effect = Create(name);
            effect.Prepare(Rate, channels);
            var voice = Voice(5, channels);
            int step = Block * channels;

            long bytes = AllocatedWhile(voice.Length / step, voice.Length / step / 2, b => effect.Process(voice.AsSpan(b * step, step)));

            Assert.Equal(0, bytes);
        }
    }

    [Fact]
    public void The_effect_chain_engine_runs_without_allocating()
    {
        var backend = new FakeAudioBackend();
        using var engine = new AudioEngine(backend);
        foreach (string name in new[] { "pitch-shift", "auto-tune with harmonies", "equalizer", "vocoder" })
        {
            engine.Effects.Add(Create(name));
        }

        engine.Start("mic", "speakers", AudioEngineOptions.FromPreset(LatencyPreset.Low));
        var input = backend.Inputs.Single();
        var output = backend.Outputs.Single();
        var voice = Voice(4);
        var played = new float[Block * output.Format.Channels];

        long bytes = AllocatedWhile(voice.Length / Block, voice.Length / Block / 2, b =>
        {
            input.Push(voice.AsSpan(b * Block, Block));
            output.Pull(played);
        });

        Assert.Equal(0, bytes);
    }

    [Fact]
    public void The_graph_engine_runs_without_allocating()
    {
        // Two microphones, effects, a split, an invert and a synchronizer into a mixer, on two outputs.
        var backend = new FakeAudioBackend { OutputFormat = new(48000, 2) };
        var graph = new AudioGraph();
        var mic = graph.Add(new InputDeviceNode { DeviceId = "mic" });
        var line = graph.Add(new InputDeviceNode { DeviceId = "line" });
        var autoTune = graph.Add(new EffectNode(Create("auto-tune with harmonies")));
        var split = graph.Add(new StereoSplitNode());
        var invert = graph.Add(new InvertNode());
        var sync = graph.Add(new SyncNode());
        var mixer = graph.Add(new MixerNode { InputCount = { Value = 3 } });
        var speakers = graph.Add(new OutputDeviceNode { DeviceId = "speakers" });
        var cable = graph.Add(new OutputDeviceNode { DeviceId = "cable" });
        graph.Connect(mic.Outputs[0], autoTune.Inputs[0]);
        graph.Connect(autoTune.Outputs[0], sync.Inputs[0]);
        graph.Connect(line.Outputs[0], split.Inputs[0]);
        graph.Connect(split.Outputs[0], sync.Inputs[1]);
        graph.Connect(split.Outputs[1], invert.Inputs[0]);
        graph.Connect(sync.Outputs[0], mixer.Inputs[0]);
        graph.Connect(sync.Outputs[1], mixer.Inputs[1]);
        graph.Connect(invert.Outputs[0], mixer.Inputs[2]);
        graph.Connect(mixer.Outputs[0], speakers.Inputs[0]);
        graph.Connect(autoTune.Outputs[0], cable.Inputs[0]);
        using var engine = new GraphEngine(backend, graph);
        engine.Start(AudioEngineOptions.FromPreset(LatencyPreset.Low, monoProcessing: false));

        var inputs = backend.Inputs.ToArray();
        var outputs = backend.Outputs.ToArray();
        var voice = Voice(4);
        var played = outputs.Select(o => new float[Block * o.Format.Channels]).ToArray();

        long bytes = AllocatedWhile(voice.Length / Block, voice.Length / Block / 2, b =>
        {
            foreach (var input in inputs)
            {
                input.Push(voice.AsSpan(b * Block, Block));
            }

            for (int o = 0; o < outputs.Length; o++)
            {
                outputs[o].Pull(played[o]);
            }
        });

        Assert.Equal(0, bytes);
    }
}
