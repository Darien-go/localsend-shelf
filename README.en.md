<div align="center">

<img src="docs/assets/cover-hero.png" alt="LocalSend Shelf — Drop files from your phone straight into any chat on Windows 11" width="100%" />

<br />

# LocalSend Shelf

<p>
  <a href="README.md">简体中文</a> · <strong>English</strong>
</p>

<p>
  <a href="https://github.com/Darien-go/localsend-shelf/releases/latest"><img src="https://img.shields.io/github/v/release/Darien-go/localsend-shelf?style=flat-square&color=0F766E&label=Release" alt="Latest Release" /></a>
  <img src="https://img.shields.io/badge/Windows%2011-x64-0F766E?style=flat-square&logo=windows11&logoColor=white" alt="Windows 11 x64" />
  <img src="https://img.shields.io/badge/.NET-10%20LTS-0F766E?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 10 LTS" />
  <img src="https://img.shields.io/badge/UI-English%20%2F%20中文-14B8A6?style=flat-square" alt="Bilingual EN / ZH" />
  <img src="https://img.shields.io/badge/License-MIT-1E293B?style=flat-square" alt="MIT License" />
</p>

<p>
  <a href="#why-localsend-shelf">Why</a> ·
  <a href="#key-features">Features</a> ·
  <a href="#quick-start">Download</a> ·
  <a href="#building-from-source">Build</a> ·
  <a href="#license--notices">License</a>
</p>

</div>

---

## Why LocalSend Shelf

[LocalSend](https://localsend.org/) makes LAN transfers between iPhone and Windows 11 effortless — until the last mile: digging through Downloads, hitting `.HEIC` upload errors in browsers/chats, and leaving temporary screenshots piling up.

| Without Shelf | With **LocalSend Shelf** |
| :--- | :--- |
| Alt-Tab to Explorer and hunt through Downloads | **Quietly slides out in the bottom-right** without stealing keyboard focus |
| iPhone `.HEIC` fails in chats/web forms or rotates sideways | **Auto-converts on drag & copy** with clean filenames, orientation & color |
| Mixed transfers (photos + screen recordings / PDFs) split your workflow | **Photos + videos / PDFs / docs** land together, ready to drag in one batch |
| Temporary files pile up, yet auto-delete tools feel risky | **Tucks back into the tray**; original files stay strictly read-only by default |

---

## Key Features

- **100% offline & local-only**: **Zero network requests, zero telemetry, zero uploads** — discovery, decoding, conversion, and caching all stay strictly on your PC.
- **Focus-safe & calm**: Lives in the system tray (never the taskbar), zero accidental screen-edge triggers, and automatically suppresses popups during fullscreen apps or presentations.
- **Zero-config discovery**: Automatically detects standard, portable, and Microsoft Store (MSIX) LocalSend installations — including redirected Windows Downloads folders on non-`C:` drives.
- **Instant Apple HEIC & Live Photo folding**: Single-pass clipboard copy (`Ctrl+V`) and clean drag-out sRGB JPEG conversion (original filename preserved, no hash suffixes); paired iPhone Live Photos (`.HEIC`/`.JPG` + short `.MOV`) fold into one `LIVE` card with right-click video copy/play/split.
- **Videos, PDFs, metadata & smart filter**: Generates Windows Shell thumbnails, video duration & PDF page badges with zero heavy engines; on-demand category filter pills (`All / Photos / Videos / Docs`) appear automatically when mixed file types arrive.
- **Zero-delay native preview**: Single-click copy remains instant (0 ms delay); open files in their Windows default app via the video ▶ overlay, hover preview icon, or context menu — protected by a strict local-drive media/document allowlist.
- **Bilingual UI (English / 简体中文)**: Automatically follows your Windows display language, or switch anytime in Settings.
- **Safety-first file handling**: Original files are never modified by default. Dismissing a card hides it from the shelf only; manual or optional scheduled cleanup strictly uses the Windows Recycle Bin with per-volume safety checks and pinned-item protection.

<details>
<summary><b>Technical & safety architecture</b></summary>

- **Imaging pipeline**: Native Windows 11 WIC for standard formats; WIC-first for HEIC with automatic pure-managed `Openize.HEIC` fallback (fast embedded `thmb` thumbnails, Apple `grid` `iref/dimg` color inheritance, and 7-byte `nclx` SDR validation).
- **Per-Monitor mixed DPI**: Physical-pixel tray-monitor positioning with post-show DPI re-lock, plus a 500 ms arrival grace period and edge-detected touchpad dismissal.
- **Recycle Bin guarantees**: Uses modern `IFileOperation` without nuke warnings, pre-checks registry `NukeOnDelete` per volume (failing closed rather than permanently deleting), and verifies NTFS file identity, size, and timestamp before scheduled sweeps.

</details>

---

## Quick Start

Two portable Windows 11 (x64) archives are published on [**GitHub Releases (Latest)**](https://github.com/Darien-go/localsend-shelf/releases/latest) (zero third-party native DLLs, shipped with UTF-8 no-BOM `SHA256SUMS.txt` and full upstream licenses):

| Package | Size | Best for | Notes |
| :--- | :---: | :--- | :--- |
| **Portable (Recommended)**<br/>`LocalSendShelf-v*-win-x64-portable.zip` | ~67 MB | **Most Windows 11 users (including ARM64 via Prism)** | Bundles `.NET 10` runtime — unzip and run |
| **Lightweight Single-File**<br/>`LocalSendShelf-v*-win-x64-lightweight.zip` | ~0.74 MB | Developers with x64 `.NET 10 Desktop Runtime` installed | Uses system runtime — single `LocalSendShelf.exe` |

Verify the download checksum in Windows PowerShell against `SHA256SUMS.txt`:

```powershell
Get-FileHash .\LocalSendShelf-v1.1.0-win-x64-portable.zip -Algorithm SHA256
```

<details>
<summary><b>Install with an AI Agent (Claude Code / Antigravity / Codex / Cursor)</b></summary>

```text
Please safely install (or upgrade) the open-source Windows 11 app LocalSend Shelf on this PC by following these steps strictly:

1. Official source only: Fetch the latest release exclusively from https://github.com/Darien-go/localsend-shelf/releases/latest (never use third-party mirrors).
2. Choose the right archive: If `$env:PROCESSOR_ARCHITECTURE` is ARM64, download `*-win-x64-portable.zip` (~67 MB). On AMD64/x64, run `dotnet --list-runtimes` and pick `*-win-x64-lightweight.zip` (~0.72 MB) only if x64 `Microsoft.WindowsDesktop.App 10.x` is already installed; otherwise pick `*-win-x64-portable.zip`.
3. Verify integrity: Download `SHA256SUMS.txt` from the same release and strictly verify the archive's SHA-256 hash using `Get-FileHash`; abort immediately on any mismatch.
4. Stop existing instance, extract & unblock: Gracefully stop any running `LocalSendShelf` process, extract the archive to `%LOCALAPPDATA%\Programs\LocalSendShelf` (never touch my personal files), and — only after SHA-256 verification succeeds — run `Get-ChildItem -Path "$env:LOCALAPPDATA\Programs\LocalSendShelf" -Recurse | Unblock-File` to remove the `Zone.Identifier` download mark (or tell me to click "More info -> Run anyway" if SmartScreen appears).
5. Launch detached via Explorer: Start `%LOCALAPPDATA%\Programs\LocalSendShelf\LocalSendShelf.exe` via `explorer.exe` so the tray app stays alive after this session ends, wait 2 seconds to confirm the process is running, and tell me the installed version and how to find the tray icon.
```

</details>

### First launch & uninstall
1. Unzip anywhere and double-click `LocalSendShelf.exe`. Because this is an unsigned indie open-source app, click **More info → Run anyway** on the blue Windows SmartScreen prompt once.
2. Pin the teal radar icon from the `^` tray overflow onto your taskbar for one-click access. Right-click the tray icon → **Settings…** to toggle launch at startup, language, or non-image file cards.
3. **Clean uninstall**: Turn off launch at startup, exit from the tray menu, and delete the folder. Local config & cache live in `%LOCALAPPDATA%\LocalSendShelf`; your original received files are never touched.

---

## Building from Source

Requires Windows 11 (x64) and **.NET 10 SDK**.

```powershell
# Build Release & run full automated test suite (Core / Image / System / UI)
dotnet build LocalSendShelf.sln -c Release
dotnet test LocalSendShelf.sln -c Release --no-build

# Package both lightweight & portable ZIPs + clean no-BOM SHA256SUMS.txt
.\scripts\publish-portable.ps1 -Version 1.1.0 -All
```

---

## Documentation

- [Architecture & Design (`docs/ARCHITECTURE.md`, Chinese)](docs/ARCHITECTURE.md)
- [AI Agent Install Prompts (`docs/AI-INSTALL-PROMPTS.md`, Chinese)](docs/AI-INSTALL-PROMPTS.md)
- [v1.1.0 Release Notes (`docs/RELEASE-NOTES-v1.1.0.md`)](docs/RELEASE-NOTES-v1.1.0.md)
- [v1.0.0 Release Notes (`docs/RELEASE-NOTES-v1.0.0.md`)](docs/RELEASE-NOTES-v1.0.0.md)
- [Third-Party Notices (`THIRD-PARTY-NOTICES.md`)](THIRD-PARTY-NOTICES.md)

## License & Notices

- LocalSend Shelf source code is licensed under the **MIT License** ([LICENSE](LICENSE)).
- Full upstream third-party licenses are bundled in [licenses/](licenses/) and summarized in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- **HEVC Patent Notice**: The built-in fallback HEIC decoder (`Openize.HEIC`, used only when Windows HEIF/HEVC codecs are absent) is distributed under the Openize License (not an OSI MIT license and grants no third-party HEVC/H.265 patent license; see [licenses/Openize.HEIC-LICENSE.txt](licenses/Openize.HEIC-LICENSE.txt)). Please evaluate applicable HEVC patent compliance before commercial or large-scale redistribution.
