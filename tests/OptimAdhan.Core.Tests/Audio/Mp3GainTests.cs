using OptimAdhan.Core.Audio;

namespace OptimAdhan.Core.Tests.Audio;

public sealed class Mp3GainTests
{
    // MPEG-1 Layer III, 128 kbps, 44.1 kHz, stereo: 417-byte frames, 32 bytes of side information,
    // two granules × two channels of 59 bits starting at bit 20; global_gain is bits 21–28 of each.
    private static readonly byte[] Mpeg1Stereo = [0xFF, 0xFB, 0x90, 0x00];
    private static readonly int[] Mpeg1GainBits = [20 + 21, 20 + 59 + 21, 20 + 118 + 21, 20 + 177 + 21];

    // MPEG-2 Layer III, 16 kbps, 16 kHz, mono: 72-byte frames, 9 bytes of side information, one granule at bit 9.
    private static readonly byte[] Mpeg2Mono = [0xFF, 0xF3, 0x28, 0xC0];
    private static readonly int[] Mpeg2GainBits = [9 + 21];

    [Theory]
    [InlineData(false, 2)]
    [InlineData(false, -3)]
    [InlineData(true, -4)]
    public void MovesOnlyTheGlobalGainOfEveryGranule(bool mpeg1, int steps)
    {
        var (header, length, side, gainBits) = mpeg1 ? (Mpeg1Stereo, 417, 32, Mpeg1GainBits) : (Mpeg2Mono, 72, 9, Mpeg2GainBits);
        var random = new Random(7);
        var frames = Enumerable.Range(0, 3).SelectMany(_ => Frame(header, length, side, gainBits, random, gain: 150)).ToArray();

        var output = Mp3Gain.Apply(frames, steps, out var clamped);

        Assert.Equal(0, clamped);
        Assert.Equal(frames.Length, output.Length);
        for (var f = 0; f < 3; f++)
        {
            var sideStart = f * length + 4;
            foreach (var bit in gainBits)
            {
                Assert.Equal(150 + steps, ReadBits(output, sideStart * 8 + bit, 8));
            }
        }

        // Every other bit is untouched.
        var gainMask = new bool[frames.Length * 8];
        for (var f = 0; f < 3; f++)
        {
            foreach (var bit in gainBits)
            {
                for (var b = 0; b < 8; b++)
                {
                    gainMask[(f * length + 4) * 8 + bit + b] = true;
                }
            }
        }

        for (var bit = 0; bit < gainMask.Length; bit++)
        {
            if (!gainMask[bit])
            {
                Assert.Equal(ReadBits(frames, bit, 1), ReadBits(output, bit, 1));
            }
        }
    }

    [Fact]
    public void LeavesTheVbrInfoFrameAlone()
    {
        var random = new Random(3);
        var info = Frame(Mpeg1Stereo, 417, 32, Mpeg1GainBits, random, gain: 0);
        "Info"u8.CopyTo(info.AsSpan(4 + 32));
        byte[] mp3 = [.. info, .. Frame(Mpeg1Stereo, 417, 32, Mpeg1GainBits, random, gain: 150)];

        var output = Mp3Gain.Apply(mp3, -2, out var clamped);

        Assert.Equal(0, clamped);
        Assert.Equal(info, output[..417]);
        Assert.Equal(148, ReadBits(output, (417 + 4) * 8 + Mpeg1GainBits[0], 8));
    }

    [Fact]
    public void RecomputesTheCrcOfProtectedFrames()
    {
        byte[] header = [0xFF, 0xFA, 0x90, 0x00]; // protection bit 0: a CRC-16 follows the header
        var frame = new byte[417];
        header.CopyTo(frame, 0);
        new Random(5).NextBytes(frame.AsSpan(6));
        foreach (var bit in Mpeg1GainBits)
        {
            WriteBits(frame, 6 * 8 + bit, 8, 100);
        }

        var output = Mp3Gain.Apply(frame, 1, out _);

        Assert.Equal(101, ReadBits(output, 6 * 8 + Mpeg1GainBits[0], 8));
        var crc = Mp3Gain.Crc16(output.AsSpan(2, 2), output.AsSpan(6, 32));
        Assert.Equal(crc, output[4] << 8 | output[5]);
        Assert.NotEqual(Mp3Gain.Crc16(frame.AsSpan(2, 2), frame.AsSpan(6, 32)), crc);
    }

    [Fact]
    public void ClampsAtTheEndsOfTheRange()
    {
        var frame = Frame(Mpeg2Mono, 72, 9, Mpeg2GainBits, new Random(1), gain: 254);

        var output = Mp3Gain.Apply(frame, 3, out var clamped);

        Assert.Equal(1, clamped);
        Assert.Equal(255, ReadBits(output, 4 * 8 + Mpeg2GainBits[0], 8));
    }

    [Fact]
    public void RejectsDataThatIsNotMp3Frames()
    {
        Assert.Throws<InvalidDataException>(() => Mp3Gain.Apply("RIFF....WAVE"u8, 1, out _));
    }

    [Theory]
    [InlineData(-11.84, -0.26, -3)] // nearest step: −4.5 dB
    [InlineData(-16.22, -1.95, 0)]
    [InlineData(-15.34, -0.59, -1)] // 0 steps is nearer, but its peak would stay above −1 dBTP
    [InlineData(-19.30, -6.00, 2)] // quieter recordings are raised when their peaks allow it
    public void ChoosesTheNearestStepThatRespectsTheCeiling(double lufs, double truePeak, int expected)
    {
        var steps = Mp3Gain.StepsFor(new LoudnessMeasurement(lufs, truePeak, truePeak), LoudnessTarget.Default);

        Assert.Equal(expected, steps);
    }

    private static byte[] Frame(byte[] header, int length, int sideLength, int[] gainBits, Random random, int gain)
    {
        var frame = new byte[length];
        random.NextBytes(frame);
        header.CopyTo(frame, 0);
        foreach (var bit in gainBits)
        {
            WriteBits(frame, 4 * 8 + bit, 8, gain);
        }

        Assert.True(gainBits.Max() + 8 <= sideLength * 8);
        return frame;
    }

    private static int ReadBits(ReadOnlySpan<byte> data, int bit, int count)
    {
        var value = 0;
        for (var i = 0; i < count; i++, bit++)
        {
            value = (value << 1) | ((data[bit >> 3] >> (7 - (bit & 7))) & 1);
        }

        return value;
    }

    private static void WriteBits(byte[] data, int bit, int count, int value)
    {
        for (var i = count - 1; i >= 0; i--, bit++)
        {
            var mask = (byte)(1 << (7 - (bit & 7)));
            data[bit >> 3] = ((value >> i) & 1) != 0 ? (byte)(data[bit >> 3] | mask) : (byte)(data[bit >> 3] & ~mask);
        }
    }
}
