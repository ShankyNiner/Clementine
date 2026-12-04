// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// AudioEditEngine.cs converts the inputted audio file into the temprorary WAV you
// hear in Audio Studio and applies edits called by AudioEditor.xaml.cs upon export.
//
// It handles three audio engineering tasks:
//
//   1. Preview & Waveform Peaks (PreparePreviewWavAsync / ReadWavPeaks):
//        Turns ANY audio file (MP3, FLAC, OGG, Opus, M4A, AIFF...) into a tiny
//        mono 22.05 kHz WAV file, reads the raw WAV bytes directly in C#, and
//        measures the loudest spike inside 520 equal time slices ("buckets")
//        so AudioEditorWindow can draw an accurate waveform.
//   2. Censor Mixing Graph (BuildCensorFilterComplex):
//        Writes an FFmpeg "filter_complex" audio circuit that mutes your voice
//        during every censored word AND optionally mixes in a 1000 Hz
//        sine-wave TV "BLEEP" right over those exact milliseconds.
//   3. Segment Export (ExportSegmentAsync):
//        Uses instant lossless stream-copy ("-c:a copy") for simple trims/splits,
//        or encodes cleanly through our censor graph / chosen output codec.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Path = System.IO.Path;

namespace Clementine;

public enum AudioEditTab { TrimSplit, Bleep }
public enum AudioCensorKind { Bleep, Mute }

/// <summary>One start-to-end audio clip (in seconds) that will be saved as its own file.</summary>
public sealed record AudioSegment(double StartSeconds, double EndSeconds);

/// <summary>One painted Bleep or Mute region on the timeline (in seconds from start of original file).</summary>
public sealed record AudioCensorSpan(
    double StartSeconds,
    double EndSeconds,
    AudioCensorKind Kind);

/// <summary>The finished waveform summary: total length in seconds + normalized 0.0..1.0 volume peak bars.</summary>
public sealed record AudioWaveformData(
    double DurationSeconds,
    float[] Peaks);

/// <summary>The complete audio editing recipe returned by AudioEditorWindow and executed by ConversionService.</summary>
public sealed record AudioEditSpec(
    IReadOnlyList<AudioSegment> Segments,
    IReadOnlyList<AudioCensorSpan> Censors,
    double BleepFrequencyHz,
    bool FastStreamCopy,
    string OutputSuffix = "_trimmed",
    AudioEncoderId AudioEncoder = AudioEncoderId.Auto);

public static class AudioEditProcessor
{
    /// <summary>
    /// Decodes any input audio file into a lightweight mono 16-bit WAV preview file (22,050 samples/sec),
    /// then computes its visual waveform peaks on a background thread.
    /// </summary>
    public static async Task<AudioWaveformData?> PreparePreviewWavAsync(
        string inputAudioPath,
        string outputWavPath,
        int bucketCount,
        AppSettings settings,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Find(EngineKind.Ffmpeg);
        if (ffmpeg == null) return null;

        var args = new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", inputAudioPath,
            "-vn",                 // Ignore any embedded album cover art
            "-ac", "1",            // Mix down to 1 mono channel (half the file size for fast waveform reading!)
            "-ar", "22050",        // 22.05 kHz is plenty crisp for previewing speech & music
            "-c:a", "pcm_s16le",   // Uncompressed 16-bit numbers (-32768 to +32767 per sound sample)
            outputWavPath
        };

        var res = await ProcessRunner.RunAsync(ffmpeg, args, settings, ct);
        if (res.ExitCode != 0 || !File.Exists(outputWavPath)) return null;

        return await Task.Run(() => ReadWavPeaks(outputWavPath, bucketCount), ct);
    }

    /// <summary>
    /// Reads a raw WAV file straight from disk without needing any third-party audio library!
    /// How a WAV file is structured inside (like labeled boxes in a row):
    ///   - Header: Starts with the 4 letters "RIFF", file size, and "WAVE".
    ///   - "fmt " chunk: Tells us sample rate (samples per second), channels, and bits per sample (16).
    ///   - "data" chunk: Millions of tiny 16-bit numbers representing speaker vibrations!
    /// We split all those sound samples into ~520 equal buckets and find the loudest peak in each bucket (0.0 to 1.0).
    /// </summary>
    public static AudioWaveformData? ReadWavPeaks(string wavPath, int bucketCount)
    {
        using var fs = File.OpenRead(wavPath);
        using var br = new BinaryReader(fs);

        if (fs.Length < 44) return null;
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "RIFF") return null;
        br.ReadInt32(); // Total file size minus 8 bytes (skipped)
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "WAVE") return null;

        int sampleRate = 22050;
        short channels = 1;
        short bitsPerSample = 16;
        long dataOffset = -1;
        int dataSize = 0;

        // Walk chunk-by-chunk until we find "fmt " (audio format) and "data" (the actual sound samples)
        while (fs.Position + 8 <= fs.Length)
        {
            string chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
            int chunkSize = br.ReadInt32();
            if (chunkSize < 0) break;

            if (chunkId == "fmt " && chunkSize >= 16)
            {
                br.ReadInt16(); // Audio format code (1 = uncompressed PCM)
                channels = br.ReadInt16();
                sampleRate = br.ReadInt32();
                br.ReadInt32(); // Byte rate (skipped)
                br.ReadInt16(); // Block align (skipped)
                bitsPerSample = br.ReadInt16();
                if (chunkSize > 16) fs.Seek(chunkSize - 16, SeekOrigin.Current);
            }
            else if (chunkId == "data")
            {
                dataOffset = fs.Position;
                dataSize = (int)Math.Min(chunkSize, fs.Length - fs.Position);
                break;
            }
            else
            {
                // Skip unknown metadata chunks (like "LIST" or "INFO"); WAV pads odd-length chunks with 1 extra byte
                fs.Seek(chunkSize + (chunkSize % 2), SeekOrigin.Current);
            }
        }

        if (dataOffset < 0 || dataSize <= 0 || bitsPerSample != 16 || sampleRate <= 0 || channels <= 0)
            return null;

        int bytesPerFrame = channels * (bitsPerSample / 8);
        int totalFrames = dataSize / bytesPerFrame;
        double duration = (double)totalFrames / sampleRate;

        int buckets = Math.Clamp(bucketCount, 64, 1200);
        var peaks = new float[buckets];
        var raw = new byte[dataSize];
        fs.Position = dataOffset;
        int bytesRead = fs.Read(raw, 0, dataSize);
        int totalSamples = bytesRead / 2; // 2 bytes per 16-bit sample

        if (totalSamples == 0) return new AudioWaveformData(duration, peaks);

        // Find the single loudest sample inside each horizontal bar's slice of audio
        double samplesPerBucket = (double)totalSamples / buckets;
        for (int b = 0; b < buckets; b++)
        {
            int start = (int)(b * samplesPerBucket);
            int end = Math.Min(totalSamples, Math.Max(start + 1, (int)((b + 1) * samplesPerBucket)));
            int maxAbs = 0;

            for (int s = start; s < end; s++)
            {
                short val = BitConverter.ToInt16(raw, s * 2);
                // Note: Math.Abs(-32768) overflows a 16-bit short, so clamp short.MinValue safely to 32767!
                int abs = val == short.MinValue ? 32767 : Math.Abs(val);
                if (abs > maxAbs) maxAbs = abs;
            }

            // Divide by 32767 so peak loudness sits neatly between 0.0 (silence) and 1.0 (max volume)
            peaks[b] = maxAbs / 32767f;
        }

        return new AudioWaveformData(duration, peaks);
    }

    /// <summary>
    /// Builds an FFmpeg "-filter_complex" sound-mixing circuit for one exported audio clip:
    ///   Step 1: Translates every censor timestamp relative to this clip's start time (ignoring censors outside this clip).
    ///   Step 2: Drops original audio volume to 0 ("volume=0:enable='between(t,start,end)'") during every Mute &amp; Bleep span.
    ///   Step 3: If any spans are Bleeps, generates a clean 1000 Hz sine-wave tone at 32% volume (loud &amp; clear without
    ///           blowing out your ears!), turns it ON only during Bleep spans, and mixes both tracks together with "amix"!
    /// Returns null if no censors overlap this clip (so simple splits can still use instant Fast Copy!).
    /// </summary>
    public static string? BuildCensorFilterComplex(
        AudioSegment seg,
        IReadOnlyList<AudioCensorSpan> censors,
        double bleepFreqHz)
    {
        double segDur = Math.Max(0.05, seg.EndSeconds - seg.StartSeconds);

        var overlapping = new List<(double Start, double End, AudioCensorKind Kind)>();
        foreach (var c in censors)
        {
            // Shift timestamps so 0.0 means the start of THIS clip segment
            double s = Math.Max(0, c.StartSeconds - seg.StartSeconds);
            double e = Math.Min(segDur, c.EndSeconds - seg.StartSeconds);
            if (e - s >= 0.02)
                overlapping.Add((s, e, c.Kind));
        }

        if (overlapping.Count == 0) return null;

        static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        // Mute the original audio track during every overlapping Mute OR Bleep span
        var sb = new StringBuilder();
        sb.Append("[0:a]");
        for (int i = 0; i < overlapping.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"volume=0:enable='between(t,{Fmt(overlapping[i].Start)},{Fmt(overlapping[i].End)})'");
        }

        // If all censors are Silent Mutes, we're done—no sine tone needed!
        var bleeps = overlapping.Where(o => o.Kind == AudioCensorKind.Bleep).ToList();
        if (bleeps.Count == 0)
        {
            sb.Append("[outa]");
            return sb.ToString();
        }

        sb.Append("[silenced];");

        // Create a sine wave generator gated ON ("gt(sum,0)*0.32") only while inside a Bleep span, then mix!
        string sumExpr = string.Join("+", bleeps.Select(b => $"between(t,{Fmt(b.Start)},{Fmt(b.End)})"));
        double freq = Math.Clamp(bleepFreqHz, 300, 3000);
        sb.Append($"sine=frequency={Fmt(freq)}:sample_rate=44100:duration={Fmt(segDur)},");
        sb.Append($"volume='gt({sumExpr},0)*0.32':eval=frame[bleep];");
        sb.Append("[silenced][bleep]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[outa]");

        return sb.ToString();
    }

    /// <summary>Picks the output extension from the chosen AudioEncoder preset (or keeps the original extension for Auto).</summary>
    public static string ResolveOutputExtension(string inputPath, AudioEditSpec spec)
    {
        if (spec.AudioEncoder != AudioEncoderId.Auto)
        {
            var preset = MediaExportPresets.GetAudioPreset(spec.AudioEncoder);
            if (!string.IsNullOrEmpty(preset.FileExtension))
                return preset.FileExtension;
        }

        var rawExt = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        return string.IsNullOrWhiteSpace(rawExt) ? "mp3" : rawExt;
    }

    public static string[] GetAudioCodecArgs(string ext) =>
        MediaExportPresets.GetAudioCodecArgsForExtension(ext);

    /// <summary>
    /// Exports one trimmed/split (and optionally bleeped/muted) audio clip using FFmpeg.
    /// Uses instant lossless stream-copy ("-c:a copy") whenever no censors overlap and Auto format is chosen.
    /// </summary>
    public static async Task<string> ExportSegmentAsync(
        string inputPath,
        string outPath,
        AudioEditSpec spec,
        AudioSegment seg,
        AppSettings settings,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        var outExt = Path.GetExtension(outPath).TrimStart('.').ToLowerInvariant();

        string startStr = Math.Max(0, seg.StartSeconds).ToString("0.###", CultureInfo.InvariantCulture);
        string durStr = Math.Max(0.05, seg.EndSeconds - seg.StartSeconds).ToString("0.###", CultureInfo.InvariantCulture);

        string? censorGraph = BuildCensorFilterComplex(seg, spec.Censors, spec.BleepFrequencyHz);

        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-ss", startStr,
            "-t", durStr,
            "-i", inputPath
        };

        if (censorGraph != null)
        {
            // Run through our custom Mute/Bleep filter graph and encode cleanly
            args.AddRange(["-filter_complex", censorGraph, "-map", "[outa]"]);
            args.AddRange(MediaExportPresets.GetAudioEncoderArgs(spec.AudioEncoder, outExt));
        }
        else if (spec.AudioEncoder == AudioEncoderId.Auto && spec.FastStreamCopy)
        {
            // Fast lossless copy—zero re-encoding!
            args.AddRange(["-vn", "-c:a", "copy"]);
        }
        else
        {
            // Re-encode into the user's chosen audio format (MP3, WAV, FLAC, AAC, Opus, etc.)
            args.Add("-vn");
            args.AddRange(MediaExportPresets.GetAudioEncoderArgs(spec.AudioEncoder, outExt));
        }

        args.Add(outPath);

        var res = await ProcessRunner.RunAsync(ffmpeg, args, settings, ct);
        if (res.ExitCode != 0 || !File.Exists(outPath))
            throw new InvalidOperationException($"FFmpeg failed to export audio segment (exit code {res.ExitCode}).");

        return outPath;
    }

    /// <summary>Formats seconds into a clean timecode like "00:42.15" (or "1:05:12.00" for hour-long recordings).</summary>
    public static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}";
    }
}