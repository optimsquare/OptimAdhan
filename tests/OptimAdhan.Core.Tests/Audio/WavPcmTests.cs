using System.Buffers.Binary;
using OptimAdhan.Core.Audio;

namespace OptimAdhan.Core.Tests.Audio;

public sealed class WavPcmTests
{
    private static byte[] Wav(int rate, params float[][] channels)
    {
        var frames = channels[0].Length;
        var data = new byte[frames * channels.Length * 2];
        for (var i = 0; i < frames; i++)
        {
            for (var c = 0; c < channels.Length; c++)
            {
                var v = (short)Math.Clamp(Math.Round(channels[c][i] * 32768.0), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan((i * channels.Length + c) * 2), v);
            }
        }

        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write("RIFF"u8);
        w.Write(36 + data.Length);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels.Length);
        w.Write(rate);
        w.Write(rate * channels.Length * 2);
        w.Write((short)(channels.Length * 2));
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(data.Length);
        w.Write(data);
        return s.ToArray();
    }

    [Fact]
    public void ReadsSamplesPerChannel()
    {
        var wav = Wav(24000, [0.5f, -0.25f], [0f, 0.125f]);

        var (rate, channels) = WavPcm.Read(wav);

        Assert.Equal(24000, rate);
        Assert.Equal([0.5f, -0.25f], channels[0]);
        Assert.Equal([0f, 0.125f], channels[1]);
    }

    [Fact]
    public void NormalizesWithGainAloneWhenThePeaksAllowIt()
    {
        var tone = LoudnessTests.Sine(440, -6, 5, 48000);
        var wav = Wav(48000, tone, tone);

        var (output, result) = WavPcm.Normalize(wav, LoudnessTarget.Default, ditherSeed: 42);

        Assert.Equal(-16.0, result.After.IntegratedLufs, 0.05);
        Assert.True(result.After.TruePeakDbtp <= -1.0);
        Assert.Equal(0, result.PeakReductionDb);
        Assert.Equal(-16.0 - result.Before.IntegratedLufs, result.GainDb, 0.05);
        Assert.Equal(wav.Length, output.Length);
        Assert.Equal(wav[..44], output[..44]); // same header: format, rate, channels, sizes
        Assert.Equal(output, WavPcm.Normalize(wav, LoudnessTarget.Default, ditherSeed: 42).Wav); // reproducible
    }

    [Fact]
    public void LimitsOnlyThePeaksTheGainWouldPushPastTheCeiling()
    {
        // Quiet speech-like tone with a few sharp transients: raising it to −16 LUFS would clip them.
        var signal = LoudnessTests.Sine(300, -26, 6, 24000);
        for (var at = 12000; at < signal.Length; at += 24000)
        {
            for (var i = 0; i < 24; i++)
            {
                signal[at + i] += (float)(0.5 * Math.Sin(Math.PI * i / 24));
            }
        }

        var (output, result) = WavPcm.Normalize(Wav(24000, signal), LoudnessTarget.Default, ditherSeed: 1);

        Assert.True(result.PeakReductionDb > 1, $"{result}");
        Assert.True(result.LimitedPercent < 25, $"{result.LimitedPercent:F1} % limited");
        Assert.Equal(-16.0, result.After.IntegratedLufs, 0.05);
        var measured = Loudness.Measure(WavPcm.Read(output).Channels, 24000);
        Assert.True(measured.TruePeakDbtp <= -1.0, $"true peak {measured.TruePeakDbtp:F2} dBTP");
    }

    [Fact]
    public void RejectsWhatItCannotNormalizeExactly()
    {
        var wav = Wav(48000, [0.1f, 0.2f]);
        wav[34] = 24; // bits per sample

        Assert.Throws<InvalidDataException>(() => WavPcm.Read(wav));
        Assert.Throws<InvalidDataException>(() => WavPcm.Read("ID3 not a wav"u8));
    }
}
