using System.Buffers.Binary;

namespace OptimAdhan.Core.Audio;

/// <summary>What loudness normalization did to one recording.</summary>
/// <param name="Before">The recording as it was.</param>
/// <param name="After">The normalized recording.</param>
/// <param name="GainDb">Gain applied to the whole recording.</param>
/// <param name="PeakReductionDb">Most gain the true-peak limiter took away at any instant; 0 if it was not needed.</param>
/// <param name="LimitedPercent">Share of samples the limiter touched.</param>
public sealed record NormalizationResult(LoudnessMeasurement Before, LoudnessMeasurement After, double GainDb, double PeakReductionDb, double LimitedPercent);

/// <summary>
/// 16-bit PCM WAV files: reading samples and loudness normalization (gain, a true-peak limiter only where the
/// gain would push peaks past the ceiling, and TPDF dither back to 16 bits). Everything else in the file
/// (format, sample rate, channels, other chunks) stays as it is.
/// </summary>
public static class WavPcm
{
    private const double FullScale = 32768.0;

    /// <summary>The sample rate and per-channel samples (full scale ±1) of a 16-bit PCM WAV.</summary>
    /// <exception cref="InvalidDataException">Not a 16-bit PCM WAV.</exception>
    public static (int SampleRate, float[][] Channels) Read(ReadOnlySpan<byte> wav)
    {
        var (rate, channelCount, dataOffset, dataLength) = Layout(wav);
        var frames = dataLength / (2 * channelCount);
        var channels = new float[channelCount][];
        for (var c = 0; c < channelCount; c++)
        {
            channels[c] = new float[frames];
        }

        for (var i = 0; i < frames; i++)
        {
            for (var c = 0; c < channelCount; c++)
            {
                channels[c][i] = (float)(BinaryPrimitives.ReadInt16LittleEndian(wav.Slice(dataOffset + (i * channelCount + c) * 2, 2)) / FullScale);
            }
        }

        return (rate, channels);
    }

    /// <summary>
    /// Brings a WAV to the target loudness. The gain is exact; peaks the gain would push past the ceiling are held
    /// down by a look-ahead limiter (nothing else is compressed); the result is dithered back to 16 bits with a
    /// fixed seed, so the same input always gives the same file.
    /// </summary>
    public static (byte[] Wav, NormalizationResult Result) Normalize(ReadOnlySpan<byte> wav, LoudnessTarget target, uint ditherSeed)
    {
        var (rate, source) = Read(wav);
        var before = Loudness.Measure(source, rate);
        if (double.IsNegativeInfinity(before.IntegratedLufs))
        {
            throw new InvalidDataException("The recording is silent.");
        }

        var gain = target.IntegratedLufs - before.IntegratedLufs;
        var ceiling = target.TruePeakDbtp - 0.1; // margin for the limiter's own interpolation and the dither
        byte[]? output = null;
        LoudnessMeasurement after = default;
        double reduction = 0, limited = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var scale = (float)Loudness.FromDb(gain);
            var channels = source.Select(ch => ch.Select(v => v * scale).ToArray()).ToArray();
            (reduction, limited) = TruePeak.Of(channels) > Loudness.FromDb(ceiling)
                ? PeakLimiter.Limit(channels, rate, ceiling)
                : (0, 0);
            output = Write(wav, channels, ditherSeed);
            after = Loudness.Measure(Read(output).Channels, rate);
            if (after.TruePeakDbtp > target.TruePeakDbtp)
            {
                ceiling -= 0.1;
            }
            else if (Math.Abs(after.IntegratedLufs - target.IntegratedLufs) > 0.02)
            {
                gain += target.IntegratedLufs - after.IntegratedLufs; // limiting took a little loudness away
            }
            else
            {
                break;
            }
        }

        return (output!, new NormalizationResult(before, after, gain, reduction, limited));
    }

    /// <summary>A copy of the WAV with its samples replaced, quantized to 16 bits with triangular (TPDF) dither.</summary>
    public static byte[] Write(ReadOnlySpan<byte> wav, float[][] channels, uint ditherSeed)
    {
        var (_, channelCount, dataOffset, dataLength) = Layout(wav);
        var frames = dataLength / (2 * channelCount);
        if (channels.Length != channelCount || channels.Any(c => c.Length != frames))
        {
            throw new ArgumentException("The samples do not match the file's layout.", nameof(channels));
        }

        var output = wav.ToArray();
        var state = ditherSeed == 0 ? 0x9E3779B9u : ditherSeed;
        for (var i = 0; i < frames; i++)
        {
            for (var c = 0; c < channelCount; c++)
            {
                var dither = Next(ref state) + Next(ref state) - 1.0; // −1…+1 LSB, triangular
                var value = Math.Round(channels[c][i] * FullScale + dither);
                BinaryPrimitives.WriteInt16LittleEndian(
                    output.AsSpan(dataOffset + (i * channelCount + c) * 2, 2), (short)Math.Clamp(value, short.MinValue, short.MaxValue));
            }
        }

        return output;
    }

    private static double Next(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state / 4294967296.0;
    }

    private static (int Rate, int Channels, int DataOffset, int DataLength) Layout(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("Not a WAV file.");
        }

        int? rate = null, channels = null;
        var position = 12;
        while (wav.Length - position >= 8)
        {
            var id = wav.Slice(position, 4);
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(position + 4, 4)), (uint)(wav.Length - position - 8));
            var body = wav.Slice(position + 8, size);
            if (id.SequenceEqual("fmt "u8))
            {
                var format = BinaryPrimitives.ReadUInt16LittleEndian(body);
                var bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
                // 1 = PCM; 0xFFFE = extensible, whose sub-format GUID starts with the format tag.
                var pcm = format == 1 || (format == 0xFFFE && body.Length >= 26 && BinaryPrimitives.ReadUInt16LittleEndian(body[24..]) == 1);
                if (!pcm || bits != 16)
                {
                    throw new InvalidDataException($"Only 16-bit PCM WAV is supported (format {format}, {bits} bits).");
                }

                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (rate is null || channels is null)
                {
                    throw new InvalidDataException("The WAV has no format chunk before its data.");
                }

                return (rate.Value, channels.Value, position + 8, size);
            }

            position += 8 + size + (size & 1);
        }

        throw new InvalidDataException("The WAV has no data chunk.");
    }
}

/// <summary>
/// A look-ahead brick-wall limiter on true peaks: the gain starts falling a few milliseconds before a peak
/// (so there is no overshoot or click), holds it at the ceiling and recovers smoothly. Channels share one gain,
/// so the stereo image does not move. Samples away from peaks are left at unity gain.
/// </summary>
public static class PeakLimiter
{
    /// <returns>The deepest gain reduction in dB and the share of samples whose gain was reduced, in percent.</returns>
    public static (double ReductionDb, double LimitedPercent) Limit(float[][] channels, int sampleRate, double ceilingDb,
        double lookAheadMs = 2.0, double releaseMs = 50.0)
    {
        var length = channels[0].Length;
        var ceiling = Loudness.FromDb(ceilingDb);
        var needed = new double[length];
        Array.Fill(needed, 1.0);
        foreach (var channel in channels)
        {
            var envelope = TruePeak.Envelope(channel);
            for (var i = 0; i < length; i++)
            {
                if (envelope[i] > ceiling)
                {
                    needed[i] = Math.Min(needed[i], ceiling / envelope[i]);
                }
            }
        }

        var window = Math.Max(1, (int)Math.Round(lookAheadMs * sampleRate / 1000));
        var release = Math.Exp(-1.0 / (releaseMs * sampleRate / 1000));

        // Gain that is already low enough for every peak in the next `window` samples, recovering with the release time.
        var held = new double[length];
        var gain = 1.0;
        for (var i = 0; i < length; i++)
        {
            var lowest = 1.0;
            for (var j = i; j <= Math.Min(length - 1, i + window); j++)
            {
                lowest = Math.Min(lowest, needed[j]);
            }

            gain = Math.Min(lowest, 1 - (1 - gain) * release);
            held[i] = gain;
        }

        // Averaging over the window turns the steps into smooth ramps that still reach each peak's value in time.
        double sum = window + 1; // samples before the start count as unity gain
        double deepest = 1.0;
        var touched = 0;
        var audible = Loudness.FromDb(-0.1); // reductions smaller than this are not counted as limiting
        for (var i = 0; i < length; i++)
        {
            sum += held[i] - (i - window - 1 >= 0 ? held[i - window - 1] : 1.0);
            var smooth = sum / (window + 1);
            if (smooth < 1)
            {
                touched += smooth < audible ? 1 : 0;
                deepest = Math.Min(deepest, smooth);
                foreach (var channel in channels)
                {
                    channel[i] = (float)(channel[i] * smooth);
                }
            }
        }

        return (-Loudness.ToDb(deepest), 100.0 * touched / length);
    }
}
