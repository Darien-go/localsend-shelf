<div align="center">

<img src="docs/assets/cover-hero.png" alt="LocalSend Shelf — Drop files from your phone straight into any chat on Windows 11" width="100%" />

<br />

# LocalSend Shelf

<p>
  <a href="README.md">简体中文</a> · <strong>English</strong>
</p>

<p>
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

- **Focus-safe & calm**: Lives in the system tray (never the taskbar), zero accidental screen-edge triggers, and automatically suppresses popups during fullscreen apps or presentations.
- **Zero-config discovery**: Automatically detects standard, portable, and Microsoft Store (MSIX) LocalSend installations — including redirected Windows Downloads folders on non-`C:` drives.
- **Instant Apple HEIC compatibility**: Single-pass clipboard copy (`Ctrl+V`) and clean drag-out sRGB JPEG conversion (original filename preserved, no hash suffixes), even without paid Microsoft HEVC codecs.
- **Photos, videos & any file**: Generates crisp Windows Shell thumbnails for videos/PDFs and clean icon cards for documents/archives so every transfer can be copied or dragged out directly.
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

Two portable Windows 11 (x64) archives are published on **GitHub Releases** (zero third-party native DLLs, shipped with UTF-8 no-BOM `SHA256SUMS.txt` and full upstream licenses):

| Package | Size | Best for | Notes |
| :--- | :---: | :--- | :--- |
| **Portable (Recommended)**<br/>`LocalSendShelf-v*-win-x64-portable.zip` | ~67 MB | **Most Windows 11 users (including ARM64 via Prism)** | Bundles `.NET 10` runtime — unzip and run |
| **Lightweight Single-File**<br/>`LocalSendShelf-v*-win-x64-lightweight.zip` | ~0.72 MB | Developers with x64 `.NET 10 Desktop Runtime` installed | Uses system runtime — single `LocalSendShelf.exe` |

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
.\scripts\publish-portable.ps1 -Version 1.0.0 -All
```

---

## License & Notices

- LocalSend Shelf source code is licensed under the **MIT License** ([LICENSE](LICENSE)).
- Full upstream third-party licenses are bundled in [licenses/](licenses/) and summarized in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- **HEVC Patent Notice**: The built-in fallback HEIC decoder (`Openize.HEIC`, used only when Windows HEIF/HEVC codecs are absent) is distributed under the Openize License (not an OSI MIT license and grants no third-party HEVC/H.265 patent license; see [licenses/Openize.HEIC-LICENSE.txt](licenses/Openize.HEIC-LICENSE.txt)). Please evaluate applicable HEVC patent compliance before commercial or large-scale redistribution.
