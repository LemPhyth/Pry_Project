using System.Collections.Concurrent;
using System.Diagnostics;
using NAudio.Wave;

namespace Pry.App.DesktopPet;

public enum DesktopPetSoundEffect
{
    ExpandChat,
    CollapseChat,
    BowTap,
    BowTwirl,
    Poke,
    TypingInput,
    TypingDelete,
    BulkPaste,
    SendMessage,
    ReceiveReply,
    SoftClick
}

/// <summary>
/// Pure-C# procedural cute sound synthesizer &amp; lightweight async player for the desktop pet.
/// Generates soft crystalline bell, bubble-pop, and tactile star-pointer sounds in memory with zero external
/// audio files, zero UI-thread blocking, and graceful silent fallback when no audio device is available.
/// </summary>
public sealed class DesktopPetSoundEngine : IDisposable
{
    private const int SampleRate = 44100;
    private const int MaxConcurrentVoices = 4;

    private readonly ConcurrentDictionary<int, byte[]> _clipCache = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly List<WaveOutEvent> _activeVoices = [];
    private double _lastTypingMs = -1000;
    private int _typingVariant;
    private bool _disposed;

    public bool Enabled { get; set; } = true;

    public void Play(DesktopPetSoundEffect effect)
    {
        if (!Enabled || _disposed) return;

        var variant = 0;
        var nowMs = _clock.Elapsed.TotalMilliseconds;
        if (effect is DesktopPetSoundEffect.TypingInput or DesktopPetSoundEffect.TypingDelete)
        {
            // Prevent rapid key-repeat buzz while keeping crisp tactile typing feedback.
            if (nowMs - _lastTypingMs < 46.0) return;
            _lastTypingMs = nowMs;
            variant = (Interlocked.Increment(ref _typingVariant) & 0x7FFFFFFF) % 3;
        }

        var cacheKey = ((int)effect << 4) | variant;
        var wavBytes = _clipCache.GetOrAdd(cacheKey, _ => SynthesizeWavBytes(effect, variant));
        PlayWavBytesAsync(wavBytes);
    }

    public static byte[] SynthesizeWavBytes(DesktopPetSoundEffect effect, int variant = 0)
    {
        var samples = effect switch
        {
            DesktopPetSoundEffect.ExpandChat => SynthesizeExpandChat(),
            DesktopPetSoundEffect.CollapseChat => SynthesizeCollapseChat(),
            DesktopPetSoundEffect.BowTap => SynthesizeBowTap(),
            DesktopPetSoundEffect.BowTwirl => SynthesizeBowTwirl(),
            DesktopPetSoundEffect.Poke => SynthesizePoke(),
            DesktopPetSoundEffect.TypingInput => SynthesizeTypingInput(variant),
            DesktopPetSoundEffect.TypingDelete => SynthesizeTypingDelete(variant),
            DesktopPetSoundEffect.BulkPaste => SynthesizeBulkPaste(),
            DesktopPetSoundEffect.SendMessage => SynthesizeSendMessage(),
            DesktopPetSoundEffect.ReceiveReply => SynthesizeReceiveReply(),
            _ => SynthesizeSoftClick()
        };
        return EncodePcm16MonoWav(samples, SampleRate);
    }

    private void PlayWavBytesAsync(byte[] wavBytes)
    {
        _ = Task.Run(() =>
        {
            if (_disposed || !Enabled) return;
            WaveOutEvent? output = null;
            MemoryStream? ms = null;
            WaveFileReader? reader = null;
            try
            {
                lock (_gate)
                {
                    if (_disposed || _activeVoices.Count >= MaxConcurrentVoices) return;
                    output = new WaveOutEvent { DesiredLatency = 80 };
                    _activeVoices.Add(output);
                }

                ms = new MemoryStream(wavBytes, writable: false);
                reader = new WaveFileReader(ms);
                output.Init(reader);

                var capturedOut = output;
                var capturedReader = reader;
                var capturedMs = ms;
                capturedOut.PlaybackStopped += (_, _) =>
                {
                    lock (_gate) { _activeVoices.Remove(capturedOut); }
                    try { capturedOut.Dispose(); } catch { }
                    try { capturedReader.Dispose(); } catch { }
                    try { capturedMs.Dispose(); } catch { }
                };

                output.Play();
            }
            catch
            {
                if (output is not null)
                {
                    lock (_gate) { _activeVoices.Remove(output); }
                    try { output.Dispose(); } catch { }
                }
                try { reader?.Dispose(); } catch { }
                try { ms?.Dispose(); } catch { }
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WaveOutEvent[] voices;
        lock (_gate)
        {
            voices = [.. _activeVoices];
            _activeVoices.Clear();
        }
        foreach (var v in voices)
        {
            try { v.Stop(); } catch { }
            try { v.Dispose(); } catch { }
        }
    }

    // ---- Cute Crystalline / Bubble-Pop Procedural Sound Palette ----

    private static float[] SynthesizeExpandChat()
    {
        // Bright rising fifth star-chime (C6 -> G6) with soft shimmer tail
        var buf = CreateBuffer(0.185);
        MixBellNote(buf, startSec: 0.000, durationSec: 0.11, freqHz: 1046.5, endFreqHz: 1075.0, gain: 0.16);
        MixBellNote(buf, startSec: 0.048, durationSec: 0.13, freqHz: 1568.0, endFreqHz: 1585.0, gain: 0.18);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeCollapseChat()
    {
        // Cozy descending fifth fold-away (G6 -> C6)
        var buf = CreateBuffer(0.155);
        MixBellNote(buf, startSec: 0.000, durationSec: 0.085, freqHz: 1480.0, endFreqHz: 1396.9, gain: 0.14);
        MixBellNote(buf, startSec: 0.042, durationSec: 0.105, freqHz: 1046.5, endFreqHz: 987.8, gain: 0.15);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeBowTap()
    {
        // Playful bouncy bubble-pop upward chirp
        var buf = CreateBuffer(0.115);
        MixPopSweep(buf, startSec: 0.0, durationSec: 0.105, startHz: 520.0, endHz: 920.0, gain: 0.19);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeBowTwirl()
    {
        // Sparkling 4-note magical star arpeggio (C6 -> E6 -> G6 -> C7)
        var buf = CreateBuffer(0.320);
        MixBellNote(buf, 0.000, 0.12, 1046.5, 1046.5, 0.13);
        MixBellNote(buf, 0.052, 0.13, 1318.5, 1318.5, 0.14);
        MixBellNote(buf, 0.104, 0.14, 1568.0, 1568.0, 0.15);
        MixBellNote(buf, 0.156, 0.16, 2093.0, 2093.0, 0.16);
        return SoftLimit(buf);
    }

    private static float[] SynthesizePoke()
    {
        // Cheeky cute double-pop "boop-ding!"
        var buf = CreateBuffer(0.175);
        MixPopSweep(buf, 0.000, 0.070, 620.0, 980.0, 0.17);
        MixBellNote(buf, 0.055, 0.115, 1318.5, 1396.9, 0.16);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeTypingInput(int variant)
    {
        // Ultra-light crystalline pointer tick (subtle pitch variance so fast typing feels musical, never robotic)
        var baseHz = variant switch { 1 => 1046.5, 2 => 1140.0, _ => 975.0 };
        var buf = CreateBuffer(0.036);
        MixSoftTick(buf, 0.0, 0.032, baseHz, baseHz * 1.12, gain: 0.085);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeTypingDelete(int variant)
    {
        // Slightly lower soft recoil tick for backspace/delete
        var baseHz = variant switch { 1 => 670.0, 2 => 640.0, _ => 705.0 };
        var buf = CreateBuffer(0.038);
        MixSoftTick(buf, 0.0, 0.034, baseHz, baseHz * 0.84, gain: 0.085);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeBulkPaste()
    {
        // Snappy 3-step rising cascade for bulk paste / file attach
        var buf = CreateBuffer(0.150);
        MixSoftTick(buf, 0.000, 0.045, 784.0, 880.0, 0.12);
        MixSoftTick(buf, 0.032, 0.050, 987.8, 1108.7, 0.13);
        MixBellNote(buf, 0.064, 0.085, 1318.5, 1396.9, 0.14);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeSendMessage()
    {
        // Crisp upward star-launch chime (E6 -> B6 -> E7)
        var buf = CreateBuffer(0.200);
        MixPopSweep(buf, 0.000, 0.065, 880.0, 1318.5, 0.15);
        MixBellNote(buf, 0.035, 0.140, 1318.5, 1975.5, 0.16);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeReceiveReply()
    {
        // Warm friendly two-tone reply chime (A5 -> E6)
        var buf = CreateBuffer(0.230);
        MixBellNote(buf, 0.000, 0.110, 880.0, 880.0, 0.14);
        MixBellNote(buf, 0.072, 0.150, 1318.5, 1318.5, 0.16);
        return SoftLimit(buf);
    }

    private static float[] SynthesizeSoftClick()
    {
        var buf = CreateBuffer(0.042);
        MixSoftTick(buf, 0.0, 0.038, 860.0, 940.0, gain: 0.10);
        return SoftLimit(buf);
    }

    private static float[] CreateBuffer(double durationSec) =>
        new float[Math.Max(1, (int)Math.Ceiling(durationSec * SampleRate))];

    private static void MixBellNote(float[] buffer, double startSec, double durationSec, double freqHz, double endFreqHz, double gain)
    {
        var startIdx = Math.Max(0, (int)(startSec * SampleRate));
        var count = Math.Min(buffer.Length - startIdx, (int)(durationSec * SampleRate));
        if (count <= 0) return;

        double phase1 = 0, phase2 = 0, phase3 = 0;
        for (var i = 0; i < count; i++)
        {
            var u = i / (double)count;
            var t = i / (double)SampleRate;
            var attack = Math.Min(1.0, t / 0.006);
            var decay = Math.Exp(-u * 4.8) * (1.0 - Math.Pow(u, 4));
            var env = attack * decay;

            var f = freqHz + (endFreqHz - freqHz) * u;
            phase1 += 2.0 * Math.PI * f / SampleRate;
            phase2 += 2.0 * Math.PI * (f * 2.0) / SampleRate;
            phase3 += 2.0 * Math.PI * (f * 3.01) / SampleRate;

            var wave = Math.Sin(phase1) + 0.22 * Math.Sin(phase2) * Math.Exp(-u * 3.0) + 0.07 * Math.Sin(phase3) * Math.Exp(-u * 6.0);
            buffer[startIdx + i] += (float)(wave * env * gain);
        }
    }

    private static void MixPopSweep(float[] buffer, double startSec, double durationSec, double startHz, double endHz, double gain)
    {
        var startIdx = Math.Max(0, (int)(startSec * SampleRate));
        var count = Math.Min(buffer.Length - startIdx, (int)(durationSec * SampleRate));
        if (count <= 0) return;

        double phase = 0;
        for (var i = 0; i < count; i++)
        {
            var u = i / (double)count;
            var t = i / (double)SampleRate;
            var attack = Math.Min(1.0, t / 0.004);
            var decay = Math.Exp(-u * 5.2) * (1.0 - u);
            var env = attack * decay;

            var f = startHz * Math.Pow(endHz / startHz, Math.Pow(u, 0.72));
            phase += 2.0 * Math.PI * f / SampleRate;
            var wave = Math.Sin(phase) + 0.16 * Math.Sin(phase * 2.0);
            buffer[startIdx + i] += (float)(wave * env * gain);
        }
    }

    private static void MixSoftTick(float[] buffer, double startSec, double durationSec, double startHz, double endHz, double gain)
    {
        var startIdx = Math.Max(0, (int)(startSec * SampleRate));
        var count = Math.Min(buffer.Length - startIdx, (int)(durationSec * SampleRate));
        if (count <= 0) return;

        double phase = 0;
        for (var i = 0; i < count; i++)
        {
            var u = i / (double)count;
            var t = i / (double)SampleRate;
            var attack = Math.Min(1.0, t / 0.0025);
            var decay = Math.Exp(-u * 7.5);
            var env = attack * decay;

            var f = startHz + (endHz - startHz) * u;
            phase += 2.0 * Math.PI * f / SampleRate;
            var wave = Math.Sin(phase) + 0.18 * Math.Sin(phase * 2.4);
            buffer[startIdx + i] += (float)(wave * env * gain);
        }
    }

    private static float[] SoftLimit(float[] buffer)
    {
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = (float)Math.Tanh(buffer[i]);
        return buffer;
    }

    private static byte[] EncodePcm16MonoWav(float[] samples, int sampleRate)
    {
        var dataLength = samples.Length * 2;
        using var ms = new MemoryStream(44 + dataLength);
        using var writer = new BinaryWriter(ms);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);          // PCM chunk size
        writer.Write((short)1);    // PCM format
        writer.Write((short)1);    // Mono
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);    // Block align
        writer.Write((short)16);   // Bits per sample
        writer.Write("data"u8);
        writer.Write(dataLength);
        for (var i = 0; i < samples.Length; i++)
        {
            var clamped = Math.Clamp(samples[i], -1.0f, 1.0f);
            writer.Write((short)Math.Round(clamped * 32767.0f));
        }
        return ms.ToArray();
    }
}
