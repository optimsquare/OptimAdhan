using OptimAdhan.Core.Audio;

namespace OptimAdhan.Core.Tests.Audio;

public sealed class LoudnessTests
{
    internal static float[] Sine(double frequency, double amplitudeDbfs, double seconds, int rate, double phase = 0)
    {
        var amplitude = Loudness.FromDb(amplitudeDbfs);
        return Enumerable.Range(0, (int)(seconds * rate))
            .Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / rate + phase))).ToArray();
    }

    // EBU Tech 3341, case 1: a stereo 1 kHz sine at −23 dBFS reads −23.0 LUFS (±0.1).
    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    [InlineData(24000)]
    [InlineData(22050)]
    [InlineData(16000)]
    [InlineData(11025)]
    public void StereoSineAtMinus23ReadsMinus23AtEverySampleRate(int rate)
    {
        var tone = Sine(1000, -23, 20, rate);

        Assert.Equal(-23.0, Loudness.IntegratedLufs([tone, tone], rate), 0.1);
    }

    [Fact]
    public void MonoIsMeasuredAsItSoundsOnStereoSpeakers()
    {
        var tone = Sine(1000, -23, 20, 48000);

        Assert.Equal(-23.0, Loudness.IntegratedLufs([tone], 48000), 0.1);
        Assert.Equal(-26.01, Loudness.IntegratedLufs([tone], 48000, monoAsDualMono: false), 0.1);
    }

    // EBU Tech 3341, case 3: −36 dBFS for 10 s, −23 dBFS for 60 s, −36 dBFS for 10 s reads −23.0 LUFS (relative gate).
    [Fact]
    public void RelativeGateIgnoresQuietPassages()
    {
        var quiet = Sine(1000, -36, 10, 48000);
        var loud = Sine(1000, -23, 60, 48000);
        float[] signal = [.. quiet, .. loud, .. quiet];

        Assert.Equal(-23.0, Loudness.IntegratedLufs([signal, signal], 48000), 0.1);
    }

    [Fact]
    public void SilenceIsGatedOut()
    {
        float[] signal = [.. Sine(1000, -23, 10, 48000), .. new float[48000 * 10]];

        Assert.Equal(-23.0, Loudness.IntegratedLufs([signal, signal], 48000), 0.1);
        Assert.Equal(double.NegativeInfinity, Loudness.IntegratedLufs([new float[48000 * 5]], 48000));
    }

    [Fact]
    public void TruePeakFindsPeaksBetweenSamples()
    {
        // A full-scale sine at a quarter of the sample rate, sampled 45° off its crests: every sample is ±0.707.
        var tone = Sine(12000, 0, 1, 48000, Math.PI / 4);

        var measured = Loudness.Measure([tone], 48000);

        Assert.Equal(-3.01, measured.SamplePeakDbfs, 0.05);
        Assert.Equal(0.0, measured.TruePeakDbtp, 0.2);
    }
}
