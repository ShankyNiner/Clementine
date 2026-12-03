using System;
using System.Collections.Generic;
using System.Linq;

namespace Clementine;

public enum VideoExportPresetId
{
    FastCopy,
    Mp4H264,
    Mp4Hevc,
    MovProRes,
    WebmVp9,
    MkvH264
}

public enum AudioEncoderId
{
    Auto,
    Aac192,
    Aac320,
    Mp3_320,
    Mp3_192,
    Pcm16,
    Flac,
    Opus128,
    VorbisQ5,
    Aiff16
}

public sealed record VideoExportPreset(
    VideoExportPresetId Id,
    string Label,
    string? FixedExtension,
    AudioEncoderId DefaultAudioEncoder,
    string[] VideoArgs,
    bool UseFastStart);

public sealed record AudioExportPreset(
    AudioEncoderId Id,
    string AudioStudioLabel,
    string VideoStudioLabel,
    string FileExtension,
    string[] FfmpegArgs,
    string[] SupportedVideoContainers);

public static class MediaExportPresets
{
    public static readonly IReadOnlyList<VideoExportPreset> VideoPresets =
    [
        new(VideoExportPresetId.FastCopy,  "Fast Copy (Lossless Video)", null,   AudioEncoderId.Auto,   [], false),
        new(VideoExportPresetId.Mp4H264,   "MP4 — H.264 (Universal)",    "mp4",  AudioEncoderId.Aac192, ["-c:v", "libx264", "-preset", "fast", "-crf", "20", "-pix_fmt", "yuv420p"], true),
        new(VideoExportPresetId.Mp4Hevc,   "MP4 — H.265 / HEVC (Compact)", "mp4", AudioEncoderId.Aac192, ["-c:v", "libx265", "-preset", "fast", "-crf", "23", "-pix_fmt", "yuv420p", "-tag:v", "hvc1"], true),
        new(VideoExportPresetId.MovProRes, "MOV — ProRes 422 (Master)",  "mov",  AudioEncoderId.Pcm16,  ["-c:v", "prores_ks", "-profile:v", "2", "-vendor", "apl0", "-pix_fmt", "yuv422p10le"], false),
        new(VideoExportPresetId.WebmVp9,   "WebM — VP9 (Web)",           "webm", AudioEncoderId.Opus128, ["-c:v", "libvpx-vp9", "-crf", "30", "-b:v", "0", "-row-mt", "1", "-pix_fmt", "yuv420p"], false),
        new(VideoExportPresetId.MkvH264,   "MKV — H.264 (Archival)",     "mkv",  AudioEncoderId.Flac,   ["-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p"], false)
    ];

    public static readonly IReadOnlyList<AudioExportPreset> AudioPresets =
    [
        new(AudioEncoderId.Auto,     "Same as Source (Fast Copy)",    "Auto (Recommended)",   "",     [],                                     ["mp4", "mov", "mkv", "webm"]),
        new(AudioEncoderId.Aac192,   "AAC / M4A — 192k (Universal)",  "AAC 192k (Universal)", "m4a",  ["-c:a", "aac", "-b:a", "192k"],        ["mp4", "mov", "mkv"]),
        new(AudioEncoderId.Aac320,   "AAC / M4A — 320k (High)",       "AAC 320k (High)",      "m4a",  ["-c:a", "aac", "-b:a", "320k"],        ["mp4", "mov", "mkv"]),
        new(AudioEncoderId.Mp3_320,  "MP3 — 320k (Universal)",        "MP3 320k",             "mp3",  ["-c:a", "libmp3lame", "-b:a", "320k"], ["mp4", "mov", "mkv"]),
        new(AudioEncoderId.Mp3_192,  "MP3 — 192k (Standard)",         "MP3 192k",             "mp3",  ["-c:a", "libmp3lame", "-b:a", "192k"], ["mp4", "mov", "mkv"]),
        new(AudioEncoderId.Pcm16,    "WAV — PCM 16-bit (Uncomp.)",    "PCM 16-bit (Uncomp.)", "wav",  ["-c:a", "pcm_s16le"],                  ["mov", "mkv"]),
        new(AudioEncoderId.Flac,     "FLAC — Lossless (Archival)",    "FLAC (Lossless)",      "flac", ["-c:a", "flac"],                       ["mkv"]),
        new(AudioEncoderId.Opus128,  "Opus — 128k (Web / Voice)",     "Opus 128k (Web)",      "opus", ["-c:a", "libopus", "-b:a", "128k"],    ["webm", "mkv"]),
        new(AudioEncoderId.VorbisQ5, "OGG Vorbis — Q5 (Open)",        "OGG Vorbis (Q5)",      "ogg",  ["-c:a", "libvorbis", "-q:a", "5"],     ["webm", "mkv"]),
        new(AudioEncoderId.Aiff16,   "AIFF — PCM 16-bit (Studio)",    "PCM 16-bit (AIFF)",    "aiff", ["-c:a", "pcm_s16be"],                  [])
    ];

    public static VideoExportPreset GetVideoPreset(VideoExportPresetId id) =>
        VideoPresets.FirstOrDefault(p => p.Id == id) ?? VideoPresets[0];

    public static AudioExportPreset GetAudioPreset(AudioEncoderId id) =>
        AudioPresets.FirstOrDefault(p => p.Id == id) ?? AudioPresets[0];

    public static IReadOnlyList<AudioExportPreset> GetCompatibleAudioPresetsForVideo(string targetContainerExt)
    {
        string ext = string.IsNullOrWhiteSpace(targetContainerExt) ? "mp4" : targetContainerExt.ToLowerInvariant();
        if (ext == "m4v") ext = "mp4";
        if (ext is not ("mp4" or "mov" or "mkv" or "webm")) ext = "mp4";

        return AudioPresets
            .Where(a => a.Id == AudioEncoderId.Auto || a.SupportedVideoContainers.Contains(ext, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    public static bool IsMp4IncompatibleAudio(string? codecName)
    {
        if (string.IsNullOrWhiteSpace(codecName)) return false;
        string c = codecName.Trim().ToLowerInvariant();
        return c.StartsWith("pcm_", StringComparison.Ordinal)
            || c.StartsWith("adpcm_", StringComparison.Ordinal)
            || c is "twos" or "sowt" or "ipcm" or "alaw" or "mulaw" or "vorbis" or "opus" or "dts";
    }

    public static string[] GetAudioCodecArgsForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        "mp3"          => ["-c:a", "libmp3lame", "-b:a", "192k"],
        "wav"          => ["-c:a", "pcm_s16le"],
        "flac"         => ["-c:a", "flac"],
        "ogg"          => ["-c:a", "libvorbis", "-q:a", "5"],
        "opus"         => ["-c:a", "libopus", "-b:a", "128k"],
        "aiff" or "aif"=> ["-c:a", "pcm_s16be"],
        "m4a" or "aac" => ["-c:a", "aac", "-b:a", "192k"],
        _              => ["-c:a", "aac", "-b:a", "192k"]
    };

    public static string[] GetAudioEncoderArgs(AudioEncoderId encoderId, string fallbackExt)
    {
        if (encoderId == AudioEncoderId.Auto)
            return GetAudioCodecArgsForExtension(fallbackExt);

        var preset = GetAudioPreset(encoderId);
        return preset.FfmpegArgs.Length > 0
            ? preset.FfmpegArgs
            : GetAudioCodecArgsForExtension(fallbackExt);
    }
}