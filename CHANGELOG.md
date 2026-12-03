# Changelog

All notable changes to Clementine will be documented in this file.

## [1.0.0] - 2026-12-03

### Added
- **Context-Aware Radial Wheel:** Hold drag hotkeys while dragging files in Windows Explorer to summon Convert Mode or Tools Mode right at your cursor.
- **Format Conversions:** Local, offline conversions for Images, Video, Audio, PDFs, Documents, Subtitles, and Archives (including two-stage `.tar.gz` extraction/repacking).
- **Creative Studios:**
  - **Video Studio:** Timeline trim, multi-clip split, aspect-ratio crop, 90-degree rotation, camera Display Matrix orientation handling, and lossless/H.264/HEVC/ProRes/VP9 presets.
  - **Audio Studio:** Waveform trim/split, 1000 Hz Bleep & Mute censor regions, loudness normalization, and channel mixing.
  - **Photo Studio & Utilities:** Crop, Adjust, Annotate, Redact, Collage Grid builder, Multi-Image PDF builder, and QR Code Reader.
  - **PDF Studio:** Visual page organizer, multi-PDF merge, and split-into-parts export.
  - **Metadata Studio (Single & Batch):** GPS/Device/PII privacy scanning, one-click full scrub or sensitive-only strip, shared batch tagging, and custom `+ Add Field` support across Audio, Video, PDF, Office, PNG, and JPEG.
- **Clutter-Free Batch Folders:** Multi-file batches and multi-output splits automatically organize into `Batch - <Action> - <Timestamp>` folders without opening new Explorer windows.
- **Control Window & System Tray:** Expandable Recent Jobs diagnostic console with copyable full error logs, smooth rounded orange scrollbars, customizable keyboard & Mouse 4/5 activation macros, performance profiles, live engine version checks, and crash logging.
- **Distribution:** Self-contained Windows x64 Portable ZIP and Per-User / All-Users Inno Setup installer with automatic SHA-256 checksums.