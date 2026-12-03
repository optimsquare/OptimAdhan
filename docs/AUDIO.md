# Adhan audio library

OptimAdhan bundles seven Adhan recordings. Users only ever see generic names, **Adhan 1** to
**Adhan 7**. Reciters, mosques and source titles are not shown anywhere in the app, and the packed
files carry none of the original tags.

## Library

| ID | Name in the app | Length | Format of the source | Notes |
|---|---|---|---|---|
| `adhan-1` | Adhan 1 | 3:39 | MP3 128 kbps, 44.1 kHz stereo | Best quality. **Default for new installs.** |
| `adhan-2` | Adhan 2 | 3:22 | MP3 16 kbps, 16 kHz mono | Low bitrate: acceptable on laptop speakers, thin on good ones |
| `adhan-3` | Adhan 3 | 3:24 | MP3 16 kbps, 16 kHz mono | Low bitrate; may be the same muezzin as Adhan 2 (listen to confirm) |
| `adhan-4` | Adhan 4 | 3:05 | MP3 16 kbps, 16 kHz mono | Low bitrate |
| `adhan-5` | Adhan 5 | 3:21 | MP3 8 kbps, 11 kHz mono | Formerly "Makkah" (alias `makkah`). Very low bitrate |
| `adhan-6` | Adhan 6 | 1:36 | MP3 8 kbps, 11 kHz mono | Formerly "Madinah" (alias `madina`). Very low bitrate |
| `adhan-7` | Adhan 7 | 3:07 | MP3 64 kbps VBR, 22 kHz stereo | A Fajr Adhan (tagged "أذان الفجر"), so it includes "as-salatu khayrun min an-nawm" |

All seven decode and play through Windows Media Foundation (checked on Windows 11). Lengths were
measured with Media Foundation.

### Dua after the Adhan

| ID | File in the app | Length | Format of the source | Notes |
|---|---|---|---|---|
| `dua-after-adhan` | `Dua/dua-after-adhan.oadh` | 0:24 | WAV PCM 16-bit, 48 kHz stereo | One recording for all five prayers, whichever Adhan played |

Played only when **Settings → Adhan and sounds → Play Dua After Adhan** is on (off by default), and only
after an Adhan that played to the end: never after one that was stopped, muted, skipped, silent
(full-screen quiet mode) or switched off, and never after a preview. The source WAV is kept unchanged in
`assets/audio/dua-source/` (git-ignored, like the Adhan MP3s); packing drops its `LIST/INFO` chunk
(the encoder name) and normalizes its loudness (see [Loudness](#loudness)).

### Ramadan reminders

The eight spoken Sehri and Iftar countdowns (WAV PCM 16-bit, 24 kHz mono, 6–11 s each) are packed the same
way into `Reminders/<key>.oadh`, keyed as in `sounds.json` (`sehri_15_min_before` … `iftar_1_min_before`).
Their WAVs carry no metadata; packing only normalizes their loudness. The originals are
in `assets/audio/reminder-source/` (git-ignored; earlier versions of the repository contain them).

## How it fits together

```
assets/audio/adhan-source/            originals, never modified (MP3s are git-ignored)
  library.json                        which source becomes which adhan-N (and the Dua); the loudness target
assets/audio/dua-source/              the Dua's original WAV, never modified (git-ignored)
assets/audio/reminder-source/         the spoken Ramadan reminder WAVs, never modified (git-ignored)
tools/pack-adhan-audio.cs             strips MP3 tags / WAV metadata chunks, normalizes loudness, packs, verifies
src/OptimAdhan.App/Assets/Audio/
  Adhan/adhan-1.oadh … adhan-7.oadh   what ships in the app and the MSI
  Dua/dua-after-adhan.oadh            the Dua after the Adhan
  Reminders/<key>.oadh                the 8 spoken Sehri/Iftar countdowns (sehri_15_min_before …)
  sounds.json                         id, display name, file, aliases, Fajr flag; "dua" file
```

Settings store sound IDs only. `AdhanSettings.DefaultSoundId` is the Default Adhan; each prayer's
`PrayerAlert.SoundId` is `null` to follow it, or an ID to override it. Old IDs (`makkah`, `madina`)
resolve through the `aliases` in `sounds.json`.

## Loudness

Every packed recording is normalized to one level, so switching Adhans, previewing them, or hearing the Dua
right after the Adhan never brings a jump in volume. The level is set in `library.json` (`"loudness"`):

| | |
|---|---|
| Target | **−16 LUFS** integrated (ITU-R BS.1770-4 / EBU R128 gating), the usual level for speech and streamed audio (AES TD1008, Apple) |
| Ceiling | **−1 dBTP** true peak (4× oversampled), the usual ceiling for lossy formats |
| Mono | measured as dual-mono, because Windows plays a mono file on both speakers (3 dB louder than one channel) |

−16 LUFS is about the loudest level all seven Adhans reach with gain alone: going louder would need peak
limiting, which for MP3s means re-encoding.

How the packing tool gets there, without touching the source files:

- **MP3 (the Adhans): lossless.** Each Layer III frame stores a `global_gain` per granule; one step scales the
  decoded audio by exactly 2^(1/4) (1.5 dB). The tool moves it by whole steps (as mp3gain does): nothing is
  re-encoded, bitrate and size stay the same, and it checks that the decoded result is the original times
  that factor. The step is the nearest to the target whose true peak stays under the ceiling, so an Adhan lands
  within ±0.75 LU of −16.
- **WAV (the Dua, the reminders): exact.** The gain is applied in floating point and the result dithered back to
  16 bits (TPDF, fixed seed, so repacking gives identical files). Only if the gain would push a peak past the
  ceiling does a look-ahead true-peak limiter hold that peak down (2 ms look-ahead, 50 ms release); nothing else
  is compressed, and the loudness range is unchanged.

Every application volume (Settings → Adhan and sounds) applies the same way to all of them: the Adhan, the Dua
after it, previews and reminders play through one player at the one volume, and moving the slider changes the
sound that is playing at once.

Measured by the packing tool (Windows Media Foundation decoder):

| Recording | Before | Change | After | True peak after | Processing |
|---|---|---|---|---|---|
| Adhan 1 | −11.8 LUFS | −4.5 dB | −16.3 LUFS | −4.8 dBTP | 3 gain steps, lossless |
| Adhan 2 | −8.6 | −7.5 | −16.1 | −7.3 | 5 steps, lossless; 7 samples Windows' decoder had clipped are now clean |
| Adhan 3 | −12.0 | −4.5 | −16.5 | −6.8 | 3 steps, lossless |
| Adhan 4 | −13.1 | −3.0 | −16.1 | −5.0 | 2 steps, lossless |
| Adhan 5 | −7.2 | −9.0 | −16.2 | −6.9 | 6 steps, lossless; 364 clipped samples now clean |
| Adhan 6 | −12.2 | −4.5 | −16.7 | −5.1 | 3 steps, lossless |
| Adhan 7 | −13.0 | −3.0 | −16.0 | −6.5 | 2 steps, lossless |
| Dua | −8.7 | −7.3 | −16.0 | −6.9 | gain, dither |
| Reminders (8) | −11.9 to −19.3 | −4.1 to +3.3 | −16.0 | −1.1 to −3.9 | gain, dither; 4 of them a little peak limiting (≤ 0.9 dB) |

To check the files the app ships: `dotnet run tools/pack-adhan-audio.cs -- --measure`.

## The packed format (`.oadh`)

An 8-byte header (`OADH`, format version 1, 3 reserved bytes) followed by the audio, XOR-masked
with a fixed xorshift32 keystream (`OptimAdhan.Core.Audio.PackedAudio`). At playback the file is read,
unmasked in memory and handed to the Windows media player as a stream, so no decoded copy is ever written
to disk. Reading and decoding the largest file (3.4 MB) takes about 6–10 ms.

**What it does and does not do.** Explorer, media players and tag editors cannot open the files, and
they carry no titles, artists or cover art. That stops casual copying. It is **not** encryption or DRM:
the key is in the app, so a determined user can always recover the audio, for example by reading the
code or recording the speaker output. Real encryption would add key handling and complexity without
changing that, so it was not used.

## Adding or replacing a recording

1. Put the source file in `assets/audio/adhan-source/` and add it to `library.json`.
2. From the workspace root: `dotnet run tools/pack-adhan-audio.cs` (normalizes and repacks the whole library;
   the table it prints shows each recording's loudness before and after). MP3 and 16-bit PCM WAV sources can be
   normalized.
3. Add (or update) the entry in `sounds.json`: `{ "id": "adhan-8", "name": "Adhan 8", "file": "Adhan/adhan-8.oadh" }`.
   Never reuse or renumber an existing ID: saved settings refer to it.

A plain `.mp3`/`.wav` listed in `sounds.json` also plays, with no packing and no rebuild, for example to
try out a licensed recording. It plays at its own loudness until it is packed.

## Rights holders

The Adhan recordings in OptimAdhan come from publicly available Adhan collections. We are contacting
the rights holders to confirm permission and the credit they would like. The original source files are
not kept in this repository.

**If you hold the rights to one of these recordings**, please
[open an issue](https://github.com/optimsquare/OptimAdhan/issues/new) or contact us through
[optimsquare.io](https://optimsquare.io). We will add the credit you ask for, or remove the recording in
the next update.
