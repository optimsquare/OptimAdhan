// Packs the bundled source recordings into the app's .oadh files (see docs/AUDIO.md).
// Reads assets/audio/adhan-source/library.json, strips metadata (MP3 ID3 tags: titles, artists,
// cover art; WAV LIST/INFO chunks), normalizes the loudness and writes
// src/OptimAdhan.App/Assets/Audio/<Folder>/<id>.oadh:
// "adhan" entries go to Adhan/, "dua" to Dua/, "reminders" (spoken Ramadan countdowns) to Reminders/.
//
// Loudness: every recording is brought to the library's target (library.json "loudness", default −16 LUFS
// integrated, true peak at most −1 dBTP; ITU-R BS.1770-4, mono measured as dual-mono, as Windows plays it):
//   MP3  lossless: each frame's global_gain is moved in 1.5 dB steps, nothing is re-encoded (as mp3gain does).
//   WAV  exact gain, a look-ahead true-peak limiter only if the gain would push peaks past the ceiling,
//        TPDF dither back to 16 bits.
// Source files are only read. The MP3s are decoded with Windows Media Foundation, as in the app.
//
// Usage (from the workspace root):
//   dotnet run tools/pack-adhan-audio.cs               normalize and pack everything
//   dotnet run tools/pack-adhan-audio.cs -- --measure  only measure the packed files the app ships
#:project ../src/OptimAdhan.Core/OptimAdhan.Core.csproj
#:package NAudio.Wasapi@2.2.1
#:property TargetFramework=net10.0-windows
#:property PublishAot=false

using System.Text.Json;
using NAudio.Wave;
using OptimAdhan.Core.Audio;

var root = Directory.GetCurrentDirectory();
var sourceDir = Path.Combine(root, "assets", "audio", "adhan-source");
var audioDir = Path.Combine(root, "src", "OptimAdhan.App", "Assets", "Audio");
var libraryPath = Path.Combine(sourceDir, "library.json");
if (!File.Exists(libraryPath))
{
    Console.Error.WriteLine($"Not found: {libraryPath}. Run from the workspace root.");
    return 1;
}

var measureOnly = args.Contains("--measure");
(string Section, string Folder)[] sections = [("adhan", "Adhan"), ("dua", "Dua"), ("reminders", "Reminders")];

using var library = JsonDocument.Parse(File.ReadAllText(libraryPath));
var target = LoudnessTarget.Default;
if (library.RootElement.TryGetProperty("loudness", out var loudness))
{
    target = new LoudnessTarget(loudness.GetProperty("integratedLufs").GetDouble(), loudness.GetProperty("truePeakDbtp").GetDouble());
}

Console.WriteLine(measureOnly
    ? $"Packed files, target {target.IntegratedLufs:0.0} LUFS / {target.TruePeakDbtp:0.0} dBTP"
    : $"Target {target.IntegratedLufs:0.0} LUFS integrated, true peak <= {target.TruePeakDbtp:0.0} dBTP");
Console.WriteLine(measureOnly
    ? $"{"id",-22}{"format",-24}{"LUFS",8}{"dBTP",8}{"vs target",11}"
    : $"{"id",-22}{"format",-24}{"source LUFS",12}{"dBTP",7}{"gain dB",9}{"packed LUFS",13}{"dBTP",7}  processing");

foreach (var (section, folder) in sections)
{
    if (!library.RootElement.TryGetProperty(section, out var entries))
    {
        continue;
    }

    var outputDir = Path.Combine(audioDir, folder);
    Directory.CreateDirectory(outputDir);
    foreach (var entry in entries.EnumerateArray())
    {
        var id = entry.GetProperty("id").GetString()!;
        var output = Path.Combine(outputDir, id + PackedAudio.Extension);
        if (measureOnly)
        {
            var shipped = PackedAudio.Unpack(File.ReadAllBytes(output));
            var (shippedRate, shippedChannels) = Decode(shipped);
            var m = Loudness.Measure(shippedChannels, shippedRate);
            Console.WriteLine($"{id,-22}{Describe(shipped, shippedRate, shippedChannels.Length),-24}{m.IntegratedLufs,8:0.00}{m.TruePeakDbtp,8:0.00}{m.IntegratedLufs - target.IntegratedLufs,11:+0.00;-0.00;0.00}");
            continue;
        }

        // Relative to adhan-source/, so a source can also live in a sibling folder (../dua-source/...).
        var source = Path.GetFullPath(Path.Combine(sourceDir, entry.GetProperty("source").GetString()!));
        var audio = PackedAudio.StripMetadata(File.ReadAllBytes(source));
        var (rate, channels) = Decode(audio);
        var before = Loudness.Measure(channels, rate);

        byte[] normalized;
        LoudnessMeasurement after;
        double gain;
        string processing;
        if (IsWave(audio))
        {
            var (wav, result) = WavPcm.Normalize(audio, target, ditherSeed: Fnv1a(id));
            (normalized, after, gain) = (wav, result.After, result.GainDb);
            processing = result.PeakReductionDb > 0
                ? $"gain, dither; peaks limited up to {result.PeakReductionDb:0.0} dB on {result.LimitedPercent:0.00}% of samples"
                : "gain, dither";
        }
        else
        {
            var steps = Mp3Gain.StepsFor(before, target);
            normalized = Mp3Gain.Apply(audio, steps, out var clamped);
            var (_, decoded) = Decode(normalized);
            after = Loudness.Measure(decoded, rate);
            gain = steps * Mp3Gain.StepDb;
            // Lossless means the decoded audio is the original's, scaled by exactly 2^(steps/4).
            // Samples the decoder had clipped at full scale in the original are left out: they are now intact.
            var (residual, clipped) = Residual(channels, decoded, Math.Pow(2, steps / 4.0));
            processing = $"{steps:+0;-0;0} global_gain steps, lossless (residual {Loudness.ToDb(residual):0} dBFS)"
                + (clipped > 0 ? $"; {clipped} samples the decoder clipped at full scale are now clean" : "")
                + (clamped > 0 ? $", {clamped} silent granules clamped" : "");
        }

        var packed = PackedAudio.Pack(normalized);
        if (!PackedAudio.Unpack(packed).AsSpan().SequenceEqual(normalized))
        {
            throw new InvalidOperationException($"Round trip failed for {id}");
        }

        if (after.TruePeakDbtp > target.TruePeakDbtp + 0.005)
        {
            throw new InvalidOperationException($"{id}: true peak {after.TruePeakDbtp:0.00} dBTP is above the ceiling");
        }

        File.WriteAllBytes(output, packed);
        Console.WriteLine($"{id,-22}{Describe(audio, rate, channels.Length),-24}{before.IntegratedLufs,12:0.00}{before.TruePeakDbtp,7:0.00}{gain,9:+0.00;-0.00;0.00}{after.IntegratedLufs,13:0.00}{after.TruePeakDbtp,7:0.00}  {processing}");
    }
}

return 0;

static bool IsWave(ReadOnlySpan<byte> audio) => audio.Length >= 12 && audio[..4].SequenceEqual("RIFF"u8) && audio[8..12].SequenceEqual("WAVE"u8);

static string Describe(byte[] audio, int rate, int channels) =>
    $"{(IsWave(audio) ? "WAV" : "MP3")} {rate / 1000.0:0.###} kHz {(channels == 1 ? "mono" : "stereo")}";

static (int Rate, float[][] Channels) Decode(byte[] audio)
{
    if (IsWave(audio))
    {
        return WavPcm.Read(audio);
    }

    using var reader = new StreamMediaFoundationReader(new MemoryStream(audio), new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true });
    var provider = reader.ToSampleProvider();
    var count = provider.WaveFormat.Channels;
    var interleaved = new List<float>();
    var buffer = new float[provider.WaveFormat.SampleRate * count];
    int read;
    while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
    {
        interleaved.AddRange(buffer.AsSpan(0, read));
    }

    var channels = new float[count][];
    for (var c = 0; c < count; c++)
    {
        channels[c] = new float[interleaved.Count / count];
        for (var i = 0; i < channels[c].Length; i++)
        {
            channels[c][i] = interleaved[i * count + c];
        }
    }

    return (provider.WaveFormat.SampleRate, channels);
}

static (double Worst, int Clipped) Residual(float[][] original, float[][] scaled, double factor)
{
    double worst = 0;
    var clipped = 0;
    for (var c = 0; c < original.Length; c++)
    {
        var n = Math.Min(original[c].Length, scaled[c].Length);
        for (var i = 0; i < n; i++)
        {
            if (Math.Abs(original[c][i]) >= 1f)
            {
                clipped++;
                continue;
            }

            worst = Math.Max(worst, Math.Abs(original[c][i] * factor - scaled[c][i]));
        }
    }

    return (Math.Max(worst, 1e-12), clipped);
}

// A stable seed per recording, so packing the same sources always gives the same files.
static uint Fnv1a(string text)
{
    var hash = 2166136261u;
    foreach (var ch in text)
    {
        hash = (hash ^ ch) * 16777619u;
    }

    return hash;
}
