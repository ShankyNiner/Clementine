// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// MediaExportPresets.cs holds file-type & encoder options for Video Studio and 
// Audio Studio exports.
// 
// Video and audio files have TWO parts:
//
//   1. The "Container" (the box — like .mp4, .mov, .mkv, or .webm)
//   2. The "Codec" (the language packed inside the box — like H.264, ProRes, AAC,
//      MP3, or FLAC).
//
// Since not every audio codec fits inside every video box (for example: MP4 is
// incompatible with raw uncompressed WAV/PCM audio, and WebM only works with Opus
// or Vorbis). This file stores tested FFmpeg flag combos AND compatibility rules
// so users can pick friendly labels like "MP4 — H.264 (Universal)" without needing
// to memorize cryptic FFmpeg commands.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;

namespace Clementine;

/// <summary>The 6 video export choices offered in Video Studio.</summary>
public enum VideoExportPresetId
{
    FastCopy,  // Stream-copies video without re-encoding (instant & zero quality loss)
    Mp4H264,   // Plays on virtually every phone, TV, browser, and computer
    Mp4Hevc,   // Smaller file size (H.265) for modern devices
    MovProRes, // Huge, buttery-smooth editing master format (Apple ProRes 422)
    WebmVp9,   // Open web video format (VP9)
    MkvH264    // High-quality archival Matroska container
}

/// <summary>The 10 audio encoder choices offered across Audio Studio and Video Studio.</summary>
public enum AudioEncoderId
{
    Auto,     // Keep original audio (or auto-pick the best match for the chosen container)
    Aac192,   // Universal AAC at 192 kbps
    Aac320,   // High-bitrate AAC at 320 kbps
    Mp3_320,  // Maximum-quality MP3
    Mp3_192,  // Standard MP3
    Pcm16,    // Uncompressed 16-bit WAV studio audio
    Flac,     // Lossless compressed audio (zero quality loss, smaller than WAV)
    Opus128,  // Crisp modern web/voice codec
    VorbisQ5, // Classic open-source OGG Vorbis
    Aiff16    // Uncompressed 16-bit Apple/Studio AIFF audio
}

/// <summary>
/// One complete video export recipe.
///   - FixedExtension:      Output file extension (null for FastCopy, which keeps the original extension).
///   - DefaultAudioEncoder: Best matching audio codec automatically paired with this video preset.
///   - VideoArgs:           The exact FFmpeg flags (codec, quality CRF, pixel format).
///   - UseFastStart:        If true, moves MP4 metadata to the front ("+faststart") so web videos play instantly.
/// </summary>
public sealed record VideoExportPreset(
    VideoExportPresetId Id,
    string Label,
    string? FixedExtension,
    AudioEncoderId DefaultAudioEncoder,
    string[] VideoArgs,
    bool UseFastStart);

/// <summary>
/// One complete audio export recipe, along with which video containers accept it.
/// </summary>
public sealed record AudioExportPreset(
    AudioEncoderId Id,
    string AudioStudioLabel,
    string VideoStudioLabel,
    string FileExtension,
    string[] FfmpegArgs,
    string[] SupportedVideoContainers);

public static class MediaExportPresets
{
    // -------------------------------------------------------------------------
    // VIDEO RECIPES
    // Quick FFmpeg jargon decoder:
    //   -c:v        = Video codec (e.g. libx264 = H.264, libx265 = H.265/HEVC)
    //   -crf        = Constant Rate Factor (visual quality: lower number = sharper & larger)
    //   -pix_fmt    = Color format (yuv420p ensures QuickTime, phones, and browsers can play it)
    //   -tag:v hvc1 = Tells Apple/QuickTime devices "Yes, you know how to play this HEVC file!"
    // -------------------------------------------------------------------------
    public static readonly IReadOnlyList<VideoExportPreset> VideoPresets =
    [
        new(VideoExportPresetId.FastCopy,  "Fast Copy (Lossless Video)", null,   AudioEncoderId.Auto,   [], false),
        new(VideoExportPresetId.Mp4H264,   "MP4 — H.264 (Universal)",    "mp4",  AudioEncoderId.Aac192, ["-c:v", "libx264", "-preset", "fast", "-crf", "20", "-pix_fmt", "yuv420p"], true),
        new(VideoExportPresetId.Mp4Hevc,   "MP4 — H.265 / HEVC (Compact)", "mp4", AudioEncoderId.Aac192, ["-c:v", "libx265", "-preset", "fast", "-crf", "23", "-pix_fmt", "yuv420p", "-tag:v", "hvc1"], true),
        new(VideoExportPresetId.MovProRes, "MOV — ProRes 422 (Master)",  "mov",  AudioEncoderId.Pcm16,  ["-c:v", "prores_ks", "-profile:v", "2", "-vendor", "apl0", "-pix_fmt", "yuv422p10le"], false),
        new(VideoExportPresetId.WebmVp9,   "WebM — VP9 (Web)",           "webm", AudioEncoderId.Opus128, ["-c:v", "libvpx-vp9", "-crf", "30", "-b:v", "0", "-row-mt", "1", "-pix_fmt", "yuv420p"], false),
        new(VideoExportPresetId.MkvH264,   "MKV — H.264 (Archival)",     "mkv",  AudioEncoderId.Flac,   ["-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p"], false)
    ];

    // -------------------------------------------------------------------------
    // AUDIO RECIPES
    // Quick FFmpeg jargon decoder:
    //   -c:a = Audio codec (aac, libmp3lame, pcm_s16le, flac, libopus, etc.)
    //   -b:a = Audio bitrate (e.g. 192k or 320k kilobits per second)
    //   -q:a = Variable quality level (used by OGG Vorbis)
    // -------------------------------------------------------------------------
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

    /// <summary>Looks up a video recipe by ID (falls back safely to FastCopy if not found).</summary>
    public static VideoExportPreset GetVideoPreset(VideoExportPresetId id) =>
        VideoPresets.FirstOrDefault(p => p.Id == id) ?? VideoPresets[0];

    /// <summary>Looks up an audio recipe by ID (falls back safely to Auto if not found).</summary>
    public static AudioExportPreset GetAudioPreset(AudioEncoderId id) =>
        AudioPresets.FirstOrDefault(p => p.Id == id) ?? AudioPresets[0];

    /// <summary>
    /// Filters the audio dropdown in Video Studio so you only see audio codecs that
    /// actually fit inside your chosen video format (for example, hiding AAC when exporting WebM).
    /// </summary>
    public static IReadOnlyList<AudioExportPreset> GetCompatibleAudioPresetsForVideo(string targetContainerExt)
    {
        string ext = string.IsNullOrWhiteSpace(targetContainerExt) ? "mp4" : targetContainerExt.ToLowerInvariant();
        if (ext == "m4v") ext = "mp4";
        if (ext is not ("mp4" or "mov" or "mkv" or "webm")) ext = "mp4";

        return AudioPresets
            .Where(a => a.Id == AudioEncoderId.Auto || a.SupportedVideoContainers.Contains(ext, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Checks if an audio codec (like raw PCM from a camera MOV or Vorbis/Opus from WebM)
    /// is forbidden inside a standard MP4 file—telling VideoEditEngine to re-encode audio to AAC instead of crashing.
    /// </summary>
    public static bool IsMp4IncompatibleAudio(string? codecName)
    {
        if (string.IsNullOrWhiteSpace(codecName)) return false;
        string c = codecName.Trim().ToLowerInvariant();
        return c.StartsWith("pcm_", StringComparison.Ordinal)
            || c.StartsWith("adpcm_", StringComparison.Ordinal)
            || c is "twos" or "sowt" or "ipcm" or "alaw" or "mulaw" or "vorbis" or "opus" or "dts";
    }

    /// <summary>Picks sensible default FFmpeg audio flags just from a file extension like "mp3" or "wav".</summary>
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

    /// <summary>
    /// Returns the exact FFmpeg audio encoder flags for a chosen AudioEncoderId,
    /// falling back to the extension's default codec when "Auto" is selected.
    /// </summary>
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