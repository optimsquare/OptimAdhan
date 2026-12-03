namespace OptimAdhan.Core.Audio;

/// <summary>Integrated loudness and peaks of a recording.</summary>
/// <param name="IntegratedLufs">ITU-R BS.1770-4 gated loudness; negative infinity for silence.</param>
/// <param name="TruePeakDbtp">Highest peak including those between samples (4× oversampled).</param>
/// <param name="SamplePeakDbfs">Highest sample value.</param>
public readonly record struct LoudnessMeasurement(double IntegratedLufs, double TruePeakDbtp, double SamplePeakDbfs);

/// <summary>The loudness every bundled recording is normalized to (see docs/AUDIO.md).</summary>
/// <param name="IntegratedLufs">Target integrated loudness.</param>
/// <param name="TruePeakDbtp">Ceiling no true peak may exceed.</param>
public readonly record struct LoudnessTarget(double IntegratedLufs, double TruePeakDbtp)
{
    /// <summary>−16 LUFS / −1 dBTP: the common level for speech and streamed audio (AES TD1008, Apple).</summary>
    public static LoudnessTarget Default { get; } = new(-16.0, -1.0);
}

/// <summary>
/// Loudness meter after ITU-R BS.1770-4 and EBU R128: K-weighting, 400 ms blocks with 75 % overlap,
/// −70 LUFS absolute and −10 LU relative gates; true peak by 4× oversampling (Annex 2).
/// Used by the audio packing tool, not at playback.
/// </summary>
public static class Loudness
{
    private const double AbsoluteGate = -70.0;
    private const double RelativeGate = -10.0;

    /// <param name="channels">Samples per channel, full scale ±1. Mono and stereo are supported (all channel weights 1).</param>
    /// <param name="sampleRate">Hz.</param>
    /// <param name="monoAsDualMono">
    /// Measure a mono recording as it sounds on stereo speakers: Windows plays it on both channels, 3 dB louder than a
    /// single channel (the same as ffmpeg's loudnorm dual_mono option).
    /// </param>
    public static LoudnessMeasurement Measure(IReadOnlyList<float[]> channels, int sampleRate, bool monoAsDualMono = true) =>
        new(IntegratedLufs(channels, sampleRate, monoAsDualMono), ToDb(TruePeak.Of(channels)), ToDb(SamplePeak(channels)));

    public static double IntegratedLufs(IReadOnlyList<float[]> channels, int sampleRate, bool monoAsDualMono = true)
    {
        ArgumentOutOfRangeException.ThrowIfZero(channels.Count);
        var length = channels[0].Length;
        var segments = (int)((long)length * 10 / sampleRate); // complete 100 ms steps
        if (segments < 4)
        {
            return double.NegativeInfinity; // shorter than one 400 ms block
        }

        // Energy of each 100 ms step, summed over channels; a block is four consecutive steps.
        var energy = new double[segments];
        var counts = new int[segments];
        foreach (var channel in channels)
        {
            var filter = new KWeighting(sampleRate);
            for (var s = 0; s < segments; s++)
            {
                var start = (int)((long)s * sampleRate / 10);
                var end = (int)((long)(s + 1) * sampleRate / 10);
                double sum = 0;
                for (var i = start; i < end; i++)
                {
                    var y = filter.Process(channel[i]);
                    sum += y * y;
                }

                energy[s] += sum;
                counts[s] = end - start;
            }
        }

        var weight = channels.Count == 1 && monoAsDualMono ? 2.0 : 1.0;
        var blocks = new double[segments - 3];
        for (var b = 0; b < blocks.Length; b++)
        {
            var e = energy[b] + energy[b + 1] + energy[b + 2] + energy[b + 3];
            var n = counts[b] + counts[b + 1] + counts[b + 2] + counts[b + 3];
            blocks[b] = weight * e / n;
        }

        var absolute = blocks.Where(z => BlockLoudness(z) > AbsoluteGate).ToArray();
        if (absolute.Length == 0)
        {
            return double.NegativeInfinity;
        }

        var relative = BlockLoudness(absolute.Average()) + RelativeGate;
        var gated = absolute.Where(z => BlockLoudness(z) > relative).ToArray();
        return BlockLoudness(gated.Average());
    }

    public static double SamplePeak(IReadOnlyList<float[]> channels)
    {
        var peak = 0f;
        foreach (var channel in channels)
        {
            foreach (var v in channel)
            {
                peak = Math.Max(peak, Math.Abs(v));
            }
        }

        return peak;
    }

    public static double ToDb(double linear) => 20 * Math.Log10(linear);

    public static double FromDb(double db) => Math.Pow(10, db / 20);

    private static double BlockLoudness(double meanSquare) => -0.691 + 10 * Math.Log10(meanSquare);

    /// <summary>
    /// The BS.1770 pre-filter (high shelf, then high pass) for any sample rate, from the analogue parameters that
    /// reproduce the standard's 48 kHz coefficients (as in libebur128).
    /// </summary>
    private sealed class KWeighting
    {
        private readonly Biquad _shelf;
        private readonly Biquad _highPass;

        public KWeighting(int rate)
        {
            {
                const double f0 = 1681.974450955533, g = 3.999843853973347, q = 0.7071752369554196;
                var k = Math.Tan(Math.PI * f0 / rate);
                var vh = Math.Pow(10, g / 20);
                var vb = Math.Pow(vh, 0.4996667741545416);
                var a0 = 1 + k / q + k * k;
                _shelf = new Biquad(
                    (vh + vb * k / q + k * k) / a0, 2 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0,
                    2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
            }
            {
                const double f0 = 38.13547087602444, q = 0.5003270373238773;
                var k = Math.Tan(Math.PI * f0 / rate);
                var a0 = 1 + k / q + k * k;
                _highPass = new Biquad(1, -2, 1, 2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
            }
        }

        public double Process(double x) => _highPass.Process(_shelf.Process(x));
    }

    private sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        private double _z1, _z2; // transposed direct form II

        public double Process(double x)
        {
            var y = b0 * x + _z1;
            _z1 = b1 * x - a1 * y + _z2;
            _z2 = b2 * x - a2 * y;
            return y;
        }
    }
}

/// <summary>
/// Peaks between samples, found by 4× oversampling with a windowed-sinc interpolator (ITU-R BS.1770-4 Annex 2).
/// </summary>
public static class TruePeak
{
    private const int Factor = 4;
    private const int TapsPerPhase = 16;
    private const int Delay = TapsPerPhase / 2; // in input samples
    private static readonly double[][] Phases = BuildPhases();

    /// <summary>Highest true peak over all channels, linear.</summary>
    public static double Of(IReadOnlyList<float[]> channels)
    {
        double peak = 0;
        foreach (var channel in channels)
        {
            foreach (var v in Envelope(channel))
            {
                peak = Math.Max(peak, v);
            }
        }

        return peak;
    }

    /// <summary>
    /// For each sample n, the largest magnitude of the signal between n (inclusive) and n + 1 (exclusive):
    /// the sample itself and the three points interpolated after it.
    /// </summary>
    public static float[] Envelope(float[] x)
    {
        var envelope = new float[x.Length];
        for (var n = 0; n < x.Length; n++)
        {
            double peak = Math.Abs(x[n]);
            for (var k = 1; k < Factor; k++)
            {
                var phase = Phases[k];
                double v = 0;
                // Phase k at output index n + Delay gives the value at n + k/4.
                for (var j = 0; j < phase.Length; j++)
                {
                    var i = n + Delay - j;
                    if ((uint)i < (uint)x.Length)
                    {
                        v += phase[j] * x[i];
                    }
                }

                peak = Math.Max(peak, Math.Abs(v));
            }

            envelope[n] = (float)peak;
        }

        return envelope;
    }

    private static double[][] BuildPhases()
    {
        // Prototype: Kaiser-windowed sinc, length Factor·TapsPerPhase + 1, centred on Factor·Delay.
        const double beta = 8.0;
        var length = Factor * TapsPerPhase + 1;
        var centre = Factor * Delay;
        var h = new double[length];
        for (var m = 0; m < length; m++)
        {
            var t = (m - centre) / (double)Factor;
            var sinc = t == 0 ? 1 : Math.Sin(Math.PI * t) / (Math.PI * t);
            var r = (m - centre) / (double)centre;
            h[m] = sinc * BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / BesselI0(beta);
        }

        var phases = new double[Factor][];
        for (var k = 0; k < Factor; k++)
        {
            var taps = new List<double>();
            for (var m = k; m < length; m += Factor)
            {
                taps.Add(h[m]);
            }

            var sum = taps.Sum(); // unity gain at DC for every phase
            phases[k] = taps.Select(v => v / sum).ToArray();
        }

        return phases;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1;
        for (var k = 1; k < 50; k++)
        {
            term *= x / (2 * k) * (x / (2 * k));
            sum += term;
            if (term < 1e-12 * sum)
            {
                break;
            }
        }

        return sum;
    }
}
