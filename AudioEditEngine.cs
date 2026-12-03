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

public sealed record AudioSegment(double StartSeconds, double EndSeconds);

public sealed record AudioCensorSpan(
    double StartSeconds,
    double EndSeconds,
    AudioCensorKind Kind);

public sealed record AudioWaveformData(
    double DurationSeconds,
    float[] Peaks);

public sealed record AudioEditSpec(
    IReadOnlyList<AudioSegment> Segments,
    IReadOnlyList<AudioCensorSpan> Censors,
    double BleepFrequencyHz,
    bool FastStreamCopy,
    string OutputSuffix = "_trimmed",
    AudioEncoderId AudioEncoder = AudioEncoderId.Auto);

public static class AudioEditProcessor
{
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
            "-vn",
            "-ac", "1",
            "-ar", "22050",
            "-c:a", "pcm_s16le",
            outputWavPath
        };

        var res = await ProcessRunner.RunAsync(ffmpeg, args, settings, ct);
        if (res.ExitCode != 0 || !File.Exists(outputWavPath)) return null;

        return await Task.Run(() => ReadWavPeaks(outputWavPath, bucketCount), ct);
    }

    public static AudioWaveformData? ReadWavPeaks(string wavPath, int bucketCount)
    {
        using var fs = File.OpenRead(wavPath);
        using var br = new BinaryReader(fs);

        if (fs.Length < 44) return null;
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "RIFF") return null;
        br.ReadInt32();
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "WAVE") return null;

        int sampleRate = 22050;
        short channels = 1;
        short bitsPerSample = 16;
        long dataOffset = -1;
        int dataSize = 0;

        while (fs.Position + 8 <= fs.Length)
        {
            string chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
            int chunkSize = br.ReadInt32();
            if (chunkSize < 0) break;

            if (chunkId == "fmt " && chunkSize >= 16)
            {
                br.ReadInt16();
                channels = br.ReadInt16();
                sampleRate = br.ReadInt32();
                br.ReadInt32();
                br.ReadInt16();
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
        int totalSamples = bytesRead / 2;

        if (totalSamples == 0) return new AudioWaveformData(duration, peaks);

        double samplesPerBucket = (double)totalSamples / buckets;
        for (int b = 0; b < buckets; b++)
        {
            int start = (int)(b * samplesPerBucket);
            int end = Math.Min(totalSamples, Math.Max(start + 1, (int)((b + 1) * samplesPerBucket)));
            int maxAbs = 0;

            for (int s = start; s < end; s++)
            {
                short val = BitConverter.ToInt16(raw, s * 2);
                int abs = val == short.MinValue ? 32767 : Math.Abs(val);
                if (abs > maxAbs) maxAbs = abs;
            }

            peaks[b] = maxAbs / 32767f;
        }

        return new AudioWaveformData(duration, peaks);
    }

    public static string? BuildCensorFilterComplex(
        AudioSegment seg,
        IReadOnlyList<AudioCensorSpan> censors,
        double bleepFreqHz)
    {
        double segDur = Math.Max(0.05, seg.EndSeconds - seg.StartSeconds);

        var overlapping = new List<(double Start, double End, AudioCensorKind Kind)>();
        foreach (var c in censors)
        {
            double s = Math.Max(0, c.StartSeconds - seg.StartSeconds);
            double e = Math.Min(segDur, c.EndSeconds - seg.StartSeconds);
            if (e - s >= 0.02)
                overlapping.Add((s, e, c.Kind));
        }

        if (overlapping.Count == 0) return null;

        static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        sb.Append("[0:a]");
        for (int i = 0; i < overlapping.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"volume=0:enable='between(t,{Fmt(overlapping[i].Start)},{Fmt(overlapping[i].End)})'");
        }

        var bleeps = overlapping.Where(o => o.Kind == AudioCensorKind.Bleep).ToList();
        if (bleeps.Count == 0)
        {
            sb.Append("[outa]");
            return sb.ToString();
        }

        sb.Append("[silenced];");

        string sumExpr = string.Join("+", bleeps.Select(b => $"between(t,{Fmt(b.Start)},{Fmt(b.End)})"));
        double freq = Math.Clamp(bleepFreqHz, 300, 3000);
        sb.Append($"sine=frequency={Fmt(freq)}:sample_rate=44100:duration={Fmt(segDur)},");
        sb.Append($"volume='gt({sumExpr},0)*0.32':eval=frame[bleep];");
        sb.Append("[silenced][bleep]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[outa]");

        return sb.ToString();
    }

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
            args.AddRange(["-filter_complex", censorGraph, "-map", "[outa]"]);
            args.AddRange(MediaExportPresets.GetAudioEncoderArgs(spec.AudioEncoder, outExt));
        }
        else if (spec.AudioEncoder == AudioEncoderId.Auto && spec.FastStreamCopy)
        {
            args.AddRange(["-vn", "-c:a", "copy"]);
        }
        else
        {
            args.Add("-vn");
            args.AddRange(MediaExportPresets.GetAudioEncoderArgs(spec.AudioEncoder, outExt));
        }

        args.Add(outPath);

        var res = await ProcessRunner.RunAsync(ffmpeg, args, settings, ct);
        if (res.ExitCode != 0 || !File.Exists(outPath))
            throw new InvalidOperationException($"FFmpeg failed to export audio segment (exit code {res.ExitCode}).");

        return outPath;
    }

    public static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}";
    }
}