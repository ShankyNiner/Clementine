<img width="1280" height="640" alt="clementine-social-preview" src="https://github.com/user-attachments/assets/cced38c9-6591-416d-a111-42c31e848b23" />
<!-- Clementine — Radial drag-and-drop media converter and creative studio
Copyright (c) 2026 CARBERITE LLC
Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.-->

# Clementine

**A fast, offline Windows radial-menu converter and creative utility studio.**

Clementine lives quietly in your system tray and summons a context-aware radial wheel right under your cursor whenever you drag files in File Explorer—turning multi-step media conversions, exact-size compression, video/audio trimming, PDF organizing, and metadata scrubbing into a single drag-and-drop gesture.

* **100% Local & Private:** Every conversion runs locally on your machine with bundled open-source engines. No uploads, no accounts, no file-size paywalls.
* **Context-Aware Radial Wheel:** Slices automatically adapt to the file type (and single vs. multi-file selections) you're dragging.
* **Portable or Installed:** Run from a USB drive/folder with `portable.txt`, or install cleanly per-user without admin prompts.

---

## Quick Start

1. Launch **Clementine** (it stays resident in the system tray).
2. In **File Explorer**, start dragging one or more files.
3. While dragging, hold your modifier key to summon the radial wheel at your cursor:
   * **`Shift` + Drag** → **Convert Mode** (format conversions & archive packing/extraction)
   * **`Alt + Shift` + Drag** → **Tools Mode** (compression, creative studios, batch utilities)
4. Drop onto any slice. Release the modifier key or press **`Esc`** to dismiss without acting.

> **Custom Hotkeys:** Prefer `Ctrl`, `Alt`, or `Ctrl + Shift`? Switch modifier schemes live in **Control Window → Settings**.

---

## Supported Formats & Tools

### Convert Mode (`Shift` + Drag)

| Category | Supported Inputs | Export Targets |
| :--- | :--- | :--- |
| **Images** | `.jpg`, `.jpeg`, `.png`, `.heic`, `.heif`, `.webp`, `.tif`, `.tiff`, `.bmp`, `.svg`, `.gif` | JPEG, PNG, WebP, HEIC, TIFF, BMP, GIF, PDF |
| **Video** | `.mp4`, `.mov`, `.mkv`, `.avi`, `.wmv`, `.webm`, `.m4v` | MP4 (H.264), MOV, MKV, WebM (VP9), AVI, WMV, GIF, MP3 (extract audio) |
| **Audio** | `.mp3`, `.m4a`, `.wav`, `.flac`, `.ogg`, `.opus`, `.aiff` | MP3, M4A (AAC), WAV, FLAC, OGG, Opus, AIFF |
| **PDF** | `.pdf` | PNG (pages), JPEG (pages), TXT, DOCX |
| **Documents** | `.docx`, `.md`, `.txt`, `.rtf` | PDF, DOCX, TXT |
| **Subtitles** | `.srt`, `.vtt` | SRT, VTT, TXT |
| **Archives** | `.zip`, `.tar`, `.gz`, `.tgz`, `.rar`, `.7z`, Folders | Extract, ZIP, TAR.GZ, TAR |

### Tools Mode (`Alt + Shift` + Drag)

* **Exact-Size Compression:** Compress Images (target KB), Video (2-pass H.264 target MB), Audio (calculated bitrate), or PDFs to hit strict upload limits.
* **Video Studio (Trim, Split, Crop & Rotate):**
  * Interactive timeline with In/Out markers (`I` / `O`), multi-clip splits (`S`), frame-accurate visual crop with aspect-ratio presets (`16:9`, `9:16`, `1:1`, `4:3`, `4:5`), and quick 90° rotation (`R` / `Shift + R`).
  * Automatically reads camera `Display Matrix` orientation (including Sony XAVC / phone vertical video) so previews and exports stay 1:1 upright.
  * Industry-standard video & audio export presets: **Fast Copy (Lossless Video)** (with automatic PCM/`ipcm`-to-AAC safety for Windows Media Player), **MP4 H.264**, **MP4 H.265/HEVC**, **MOV ProRes 422**, **WebM VP9**, and **MKV H.264 Archival**.
* **Audio Studio (Trim, Split & Bleep/Mute):**
  * Waveform preview with In/Out trimming, multi-clip splitting, and drag-to-paint **1000 Hz Bleep** or **Silent Mute** censor regions.
  * Shares the same encoder catalog as Video Studio (`Same as Source`, `AAC`, `MP3`, `WAV PCM`, `FLAC`, `Opus`, `OGG Vorbis`, `AIFF`), plus standalone **Loudness Normalization** and **Channel Mixing** (Mono, Stereo, Left/Right, Swap).
* **Photo Studio & Image Utilities:** Visual Crop, Adjust, Rotate, Annotate, Redact, Multi-Image Collage Grid builder, Multi-Image to PDF builder, and QR Code Reader.
* **PDF Studio:** Visual drag-and-drop page reordering, multi-PDF merge, and split-into-parts export.
* **Metadata Studio (Single & Batch):**
  * Automatic privacy scanning for **GPS**, **Device/Camera**, and **Author/PII** tags.
  * One-click **Scrub All Metadata** or **Strip GPS & Device Info** (preserving non-sensitive tags), or apply shared tags across an entire batch.
  * Format-appropriate tag sets (separate Video, Audio, Image, PDF, and Office schemas) with **`+ Add Field`** custom tag support across Audio/Video, PDF `/Info`, Office `docProps/custom.xml`, PNG `tEXt`, and JPEG XMP.
* **Additional Video Tools:** Playback speed (`0.25x`–`4x`), frame Snapshot (PNG), and lossless multi-clip Join.

---

## Workflow & Console Features

* **Clutter-Free Batch Folders:** Multi-file batches and multi-output splits (Video/Audio/PDF splits, multi-page PDF-to-image renders) automatically save inside a timestamped subfolder—`Batch - <Action> - YYYY-MM-DD HH-MM-SS`—in your current folder without popping open a new Explorer window.
* **Expandable Recent Jobs Console:** Click any job card in the Control Window to expand full inputs, outputs, timings, and complete untruncated engine error logs, with an expanded-only **Copy Details / Copy Error** button. Recent jobs are also accessible directly from the system tray menu.
* **Floating Progress Pill:** Multi-monitor, DPI-aware status toast that pauses auto-dismiss on hover and provides quick **Open**, **Reveal**, **Copy Path**, and **Cancel** buttons.
* **Performance Profiles:** Switch between **Eco** (25% threads + EcoQoS), **Balanced** (50% threads), and **Turbo** (max threads) from either the tray or Settings.

---

## Installation

Clementine ships as a self-contained **Windows 10/11 (64-bit)** release—no separate .NET runtime installation is required.

### Option A: Windows Installer (Recommended)
1. Run `Clementine-v1.0.0-win-x64-Setup.exe`.
2. Choose **Install for me only** (default, installs to `%LocalAppData%\Programs\Clementine` with no admin prompt) or **Install for all users** (`C:\Program Files\Clementine`).
3. Settings, job history, and logs are stored in `%LocalAppData%\Clementine` and are preserved if you uninstall or upgrade.

### Option B: Portable ZIP
1. Extract `Clementine-v1.0.0-win-x64-portable.zip` to any folder or external drive.
2. Run `Clementine.exe`.
3. Because `portable.txt` is present in the folder, `settings.json`, `history.json`, and `clementine.log` stay self-contained inside the Clementine folder.

### SmartScreen & Checksum Verification
Because community builds are unsigned, Windows SmartScreen may display a warning on first run (**More info → Run anyway**). You can verify your download against the published SHA-256 checksums in PowerShell:

```powershell
Get-FileHash .\Clementine-v1.0.0-win-x64-Setup.exe -Algorithm SHA256
Get-FileHash .\Clementine-v1.0.0-win-x64-portable.zip -Algorithm SHA256
```

---

## Building & Packaging from Source

### Prerequisites
* Windows 10/11 (x64)
* [.NET 10 SDK](https://dotnet.microsoft.com/download)
* [Inno Setup 6](https://jrsoftware.org/isinfo.php) *(optional, required only to compile the `.exe` installer: `winget install JRSoftware.InnoSetup`)*
* Bundled engine binaries placed in `dist\Clementine\engines\`:
  * `ffmpeg\ffmpeg.exe` & `ffmpeg\ffprobe.exe`
  * `imagemagick\magick.exe`
  * `ghostscript\gswin64c.exe`
  * `qpdf\qpdf.exe`
  * `7zip\7z.exe`
  * `pandoc\pandoc.exe`
  * `exiftool\exiftool.exe` *(optional)*

### Development Build (Fast, Framework-Dependent)
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
Start-Process .\dist\Clementine\Clementine.exe
```

### Release Packaging (Self-Contained Portable ZIP + Installer)
```powershell
powershell -ExecutionPolicy Bypass -File .\package.ps1 -Version 1.0.0
```

Release artifacts are written to `dist\releases\`:
* `Clementine-v1.0.0-win-x64-portable.zip`
* `Clementine-v1.0.0-win-x64-Setup.exe`

---

## Diagnostics & Troubleshooting

Open **Control Window → System & Diagnostics** to inspect live RAM/CPU usage, verify all bundled engine versions, open `clementine.log`, or click **Copy Diagnostics** to copy a full system and engine report to your clipboard.

If an individual conversion fails, click its red **ERROR** card in **Recent Jobs** to view and copy the exact engine exit code and `stderr` output.

---

## License, Trademarks & Roadmap

* **Source Code License (v1.x):** Clementine v1.x is free and open-source software licensed under the **GNU General Public License v3.0 (GPL-3.0-only)** — see [`LICENSE`](LICENSE) for full terms. Clementine v1.x will remain free and open source.
* **Trademarks:** The **Clementine** name, icon, visual assets, and **CARBERITE LLC** branding are trademarks of **CARBERITE LLC**. While the GPLv3 grants broad rights to study, modify, and redistribute the source code under GPLv3, modified builds or forks may not be distributed under the Clementine name or logo without written permission.
* **Future Releases:** Planned **v2.0+ Studio** editions (introducing Clipboard Wheel activation, QR Code Studio, dedicated macro controller integrations, and expanded pro workflows) will be commercially licensed by **CARBERITE LLC** to fund ongoing development.
* **Contributing:** Bug reports, diagnostics, and feature requests via GitHub Issues are always welcome. Because CARBERITE LLC maintains full ownership of the codebase for future commercial releases, code pull requests require a Contributor License Agreement (CLA) before being merged.
* **Third-Party Engines:** Clementine bundles and invokes standalone open-source tools including **FFmpeg**, **ImageMagick**, **Ghostscript**, **QPDF**, **7-Zip**, **Pandoc**, and **ZXing.Net**. See [`THIRD_PARTY_NOTICES.txt`](THIRD_PARTY_NOTICES.txt) (or click **Licenses** inside the app) for full attribution and license terms.

---

* **Development Note:** Clementine was designed, architected, and tested by **CARBERITE LLC** using modern AI-assisted development workflows (Google Gemini) to accelerate implementation.

Designed and engineered by **CARBERITE LLC** — systems, UI, websites, branding, and content. 

Check us out at **carberite.com**
