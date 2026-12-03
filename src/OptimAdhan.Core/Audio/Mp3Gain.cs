namespace OptimAdhan.Core.Audio;

/// <summary>
/// Changes the loudness of an MP3 without re-encoding it, the way mp3gain does: every granule of a
/// Layer III frame carries an 8-bit <c>global_gain</c>, and one step of it scales the decoded audio by
/// 2^(1/4) (1.5 dB). Only those bytes change (plus the frame CRC, if any), so the audio quality is
/// exactly the original's and the change is reversible.
/// </summary>
public static class Mp3Gain
{
    public const double StepDb = 1.5;

    private static readonly int[] BitratesV1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] BitratesV2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] RatesV1 = [44100, 48000, 32000];

    /// <summary>
    /// The number of steps that brings a recording closest to the target loudness without its true peak
    /// going over the ceiling.
    /// </summary>
    public static int StepsFor(LoudnessMeasurement measured, LoudnessTarget target)
    {
        var steps = (int)Math.Round((target.IntegratedLufs - measured.IntegratedLufs) / StepDb, MidpointRounding.AwayFromZero);
        while (measured.TruePeakDbtp + steps * StepDb > target.TruePeakDbtp)
        {
            steps--;
        }

        return steps;
    }

    /// <summary>Returns a copy of the MP3 with every audio granule's global gain moved by <paramref name="steps"/>.</summary>
    /// <param name="mp3">MPEG-1, -2 or -2.5 Layer III frames, starting at the first frame (tags already removed).</param>
    /// <param name="clampedGranules">Granules whose gain hit the 0–255 limit (normally only digital silence).</param>
    /// <exception cref="InvalidDataException">The data is not a clean run of Layer III frames.</exception>
    public static byte[] Apply(ReadOnlySpan<byte> mp3, int steps, out int clampedGranules)
    {
        var output = mp3.ToArray();
        clampedGranules = 0;
        var position = 0;
        var frames = 0;
        while (output.Length - position >= 4)
        {
            var frame = ParseHeader(output.AsSpan(position));
            if (frame is not { } f)
            {
                throw new InvalidDataException($"No MP3 frame at byte {position}.");
            }

            if (position + f.Length > output.Length)
            {
                break; // a truncated last frame is left as it is
            }

            var span = output.AsSpan(position, f.Length);
            var sideStart = f.Protected ? 6 : 4;
            var side = span.Slice(sideStart, f.SideInfoLength);
            if (steps != 0 && !IsInfoFrame(span, sideStart + f.SideInfoLength))
            {
                for (var granule = 0; granule < f.Granules; granule++)
                {
                    for (var channel = 0; channel < f.Channels; channel++)
                    {
                        var bit = f.FirstGranuleBit + (granule * f.Channels + channel) * f.GranuleBits + 21;
                        var gain = ReadBits(side, bit, 8) + steps;
                        if (gain is < 0 or > 255)
                        {
                            clampedGranules++;
                            gain = Math.Clamp(gain, 0, 255);
                        }

                        WriteBits(side, bit, 8, gain);
                    }
                }

                if (f.Protected)
                {
                    var crc = Crc16(span.Slice(2, 2), side);
                    span[4] = (byte)(crc >> 8);
                    span[5] = (byte)crc;
                }
            }

            position += f.Length;
            frames++;
        }

        if (frames == 0)
        {
            throw new InvalidDataException("No MP3 frames found.");
        }

        return output;
    }

    private readonly record struct Frame(int Length, bool Protected, int Channels, int Granules, int SideInfoLength, int FirstGranuleBit, int GranuleBits);

    private static Frame? ParseHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || (data[1] & 0xE0) != 0xE0)
        {
            return null;
        }

        var version = (data[1] >> 3) & 3; // 0 = MPEG-2.5, 2 = MPEG-2, 3 = MPEG-1
        var layer = (data[1] >> 1) & 3; // 1 = Layer III
        var bitrateIndex = data[2] >> 4;
        var rateIndex = (data[2] >> 2) & 3;
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 15 || rateIndex == 3)
        {
            return null; // reserved values, other layers or free-format bitrate
        }

        var mpeg1 = version == 3;
        var bitrate = (mpeg1 ? BitratesV1 : BitratesV2)[bitrateIndex] * 1000;
        var rate = RatesV1[rateIndex] / (mpeg1 ? 1 : version == 2 ? 2 : 4);
        var padding = (data[2] >> 1) & 1;
        var mono = (data[3] >> 6) == 3;
        var channels = mono ? 1 : 2;
        return new Frame(
            Length: (mpeg1 ? 144 : 72) * bitrate / rate + padding,
            Protected: (data[1] & 1) == 0,
            Channels: channels,
            Granules: mpeg1 ? 2 : 1,
            SideInfoLength: mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17),
            // main_data_begin, private bits and (MPEG-1 only) scfsi come before the granules.
            FirstGranuleBit: mpeg1 ? 9 + (mono ? 5 : 3) + 4 * channels : 8 + (mono ? 1 : 2),
            GranuleBits: mpeg1 ? 59 : 63);
    }

    /// <summary>The silent first frame of a VBR/LAME file that holds the Xing/Info or VBRI header.</summary>
    private static bool IsInfoFrame(ReadOnlySpan<byte> frame, int afterSideInfo)
    {
        static bool Tag(ReadOnlySpan<byte> f, int at, ReadOnlySpan<byte> tag) => f.Length >= at + 4 && f.Slice(at, 4).SequenceEqual(tag);
        return Tag(frame, afterSideInfo, "Xing"u8) || Tag(frame, afterSideInfo, "Info"u8) || Tag(frame, 36, "VBRI"u8);
    }

    private static int ReadBits(ReadOnlySpan<byte> data, int bit, int count)
    {
        var value = 0;
        for (var i = 0; i < count; i++, bit++)
        {
            value = value << 1 | (data[bit >> 3] >> (7 - (bit & 7))) & 1;
        }

        return value;
    }

    private static void WriteBits(Span<byte> data, int bit, int count, int value)
    {
        for (var i = count - 1; i >= 0; i--, bit++)
        {
            var mask = (byte)(1 << (7 - (bit & 7)));
            data[bit >> 3] = (value >> i & 1) != 0 ? (byte)(data[bit >> 3] | mask) : (byte)(data[bit >> 3] & ~mask);
        }
    }

    /// <summary>The CRC-16 (0x8005, initial 0xFFFF) of a protected frame: header bytes 2–3, then the side information.</summary>
    public static ushort Crc16(ReadOnlySpan<byte> headerTail, ReadOnlySpan<byte> sideInfo)
    {
        var crc = 0xFFFF;
        foreach (var part in new[] { headerTail.ToArray(), sideInfo.ToArray() })
        {
            foreach (var b in part)
            {
                for (var i = 7; i >= 0; i--)
                {
                    var feedback = ((crc >> 15) ^ (b >> i)) & 1;
                    crc = (crc << 1) & 0xFFFF;
                    if (feedback != 0)
                    {
                        crc ^= 0x8005;
                    }
                }
            }
        }

        return (ushort)crc;
    }
}
