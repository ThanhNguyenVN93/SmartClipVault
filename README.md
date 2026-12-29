# SmartClipVault

![SmartClipVault](Assets/smartclipvault-cover.jpg)

**SmartClipVault** is a lightweight, privacy-first **Windows 11 Clipboard Manager, AI Prompt Vault, Local AI Assistant, Dev Utility, and Offline OCR Suite** built with .NET 10 and WPF. Everything runs 100% locally on your machine with SQLite storage—no cloud accounts, no telemetry, and no external runtime required.

---

## Download & Installation

1. Download **`SmartClipVault-Setup-v1.0.4.exe`** from the [Latest Release](https://github.com/ThanhNguyenVN93/SmartClipVault/releases/latest).
2. Run the installer (**Next → Next → Finish**). No separate .NET runtime installation is required.
3. Launch **SmartClipVault** from the Start Menu, Desktop shortcut, or system tray.

> **Upgrading from an older portable `.exe`?** The installer automatically detects running instances via the single-instance mutex and closes them cleanly before updating.

---

## Key Features

### 1. Clipboard History, Boards & QuickPaste
- **2-Column Board UI & QuickPaste (`Ctrl+Shift+V`)**: Browse recent clipboard captures alongside pinned Boards and paste with `1–9` or `Enter`.
- **Board Playbook & Sequence HUD**: Enqueue an entire Board (`▶ Run`) for step-by-step pasting with a floating mini HUD (`Skip` / `Clear`).
- **Export Board to Markdown (`.md`)**: Export all non-sensitive clips and OCR text in a Board into a clean Markdown document.
- **Double-Copy to Star & Auto-Dedupe**: Copy text twice quickly to star it, or enable **Auto-Dedupe** to bump duplicate entries instead of creating clutter.

### 2. AI Prompt Vault & Template Engine
- **Interactive Prompt Form**: Supports `{{input:Label=Default}}`, `{{input!:Required}}`, `{{multiline:Label}}`, and `{{select:Label=Opt1|Opt2}}` with **Live Preview**, **Token Counter & Budget Warning** (`8K / 32K / 128K`), and **Safe Redact**.
- **Rich Context & Filters**: Supports `{{clip}}`, `{{clip:1}}`, `{{clip:2}}`, `{{starred}}`, `{{last_output}}`, `{{include:PromptName}}`, `{{board:BoardName}}`, `{{#if ...}}...{{/if}}`, and pipe filters (`|redact`, `|trim`, `|lines:20`, `|json_pretty`, `|codeblock:cs`, `|line_numbers`, `|quote`).
- **Prompt Productivity**: `{{` autocomplete popup, **Variable Memory & Named Profiles**, **Version History (`🕒`)**, **Prompt Chaining (`Apply & Chain →`)**, **Tags & Pin (`📌`)**, **Quick Triggers (`/rev`)**, **Prompt Palette (`Ctrl+Shift+P`)**, **Prompt Manager (`📋`)**, and **JSON / Markdown (`.md`) Import & Export**.
- **Isolated Local AI (Ollama)**: Optional 100% offline LLM execution (`Ask Local AI`) with isolated runtime and models stored under `%LocalAppData%\SmartClipVault\local-ai\`, streaming responses, and one-click storage cleanup.

### 3. Dev & Power User Tools
- **Smart Preview Inspector**: Automatically detects and decodes **JWTs**, **Unix Timestamps (`ISO-8601`)**, **Tracking URLs (`utm_*`, `fbclid`)**, **Windows / WSL Paths**, **Colors (`HEX ↔ RGB ↔ HSL`)**, **IPv4/CIDR Subnets**, **Cron Expressions**, and **cURL → `fetch` / C# `HttpClient`**.
- **Special Ops**: `TSV → Markdown Table`, `Lines → JSON Array`, `Lines → SQL IN (...)`, `XML Pretty`, `Extract JSON Keys`, `SHA-256`, `MD5`, Base64, URL Encode/Decode, **QR Code Generator**, and case conversions.
- **Advanced Search Prefixes**: Filter with `app:Code`, `regex:ERR-\d+`, or `type:url|json|jwt|color|timestamp|cron|cidr|curl|image|text`.
- **Compare & Dedupe (`ClipDiffWindow`)**: Line-by-line diff of 2 selected clips, **Delete Duplicate (Keep Newer)**, **Find Similar (≥85%)**, and one-click history deduplication.

### 4. Offline OCR, Screen Snip & Image Tools
- **3-in-1 Screen Snip (`Ctrl+Shift+O`)**: Capture any screen region (with optional **⏱ 3s Delay**) to **1: OCR Text**, **2: Copy Image**, or **3: Pin Sticky Note** (always-on-top floating text/image notes).
- **Image Lightbox (`Zoom / Redact / Crop`)**: Double-click any image to zoom, drag to **Redact** sensitive areas, **Crop**, **Save to Vault**, or **Copy JPEG**.
- **OCR & Storage Optimization**: Background Windows OCR with `[OCR]` badges, `OCR (Join)` line-merging, `MaxImageWidth` auto-downscale, **Storage Insights & Cleaner**, and **Export Image + OCR** to `.html` (Base64 self-contained) or `.md`.

### 5. Security & Privacy
- **AES-256-GCM Encrypted Backups (`.scvbackup`)**: Password-protected backups using PBKDF2-SHA256 + AES-GCM, alongside Zip-Slip and Zip-Bomb protections.
- **Secret Shield & DPAPI Encryption**: Detects API keys, JWTs, credentials, and custom redact terms; encrypts sensitive text clips in SQLite and sensitive PNGs on disk with Windows DPAPI.
- **Incognito Mode (`🕶`) & Privacy Screen**: Pause capture for 15 minutes, auto-hide clips when the window loses focus, auto-clear Windows clipboard 30s after copying secrets, and apply **Per-App Rules** (auto-clean browser URLs, auto-trim terminal captures).

- **Bilingual UI & Auto-Updates**: Switch between **English** and **Tiếng Việt** in Settings, and check/verify GitHub Releases with SHA-256 integrity checks.

---

## Default Global Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+Shift+V` | Open QuickPaste |
| `Ctrl+Shift+P` | Open Prompt Palette |
| `Ctrl+Shift+O` | Open 3-in-1 Screen Snip |
| `Ctrl+Shift+M` | Toggle Main Window |
| `Ctrl+L` | Lock Vault with PIN |

---

## Getting Started & Building from Source

```powershell
# Run automated self-tests (112 test cases)
dotnet run --project SelfTest/SelfTest.csproj -c Release

# Publish self-contained single-file executable
dotnet publish SmartClipVault.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish

# Build the Windows Installer (requires Inno Setup 6)
ISCC.exe SmartClipVault.iss
```

Or run `./build-release.ps1` to run tests, publish, and generate the release archive with SHA-256 checksums.

---

## Documentation

Detailed architecture and feature documentation is available in [`docs/`](docs/00-tong-quan-kien-truc.md):
- [Architecture Overview](docs/00-tong-quan-kien-truc.md)
- [Prompt Vault & Local AI](docs/01-prompt-vault-va-local-ai.md)
- [Dev Tools & Search](docs/02-dev-tools-va-tim-kiem.md)
- [OCR, Image Tools & Storage](docs/03-ocr-anh-va-luu-tru.md)
- [Security & Packaging](docs/04-bao-mat-va-dong-goi.md)
- [Full File Map](docs/05-ban-do-toan-bo-file.md)

---

## License & Copyright

Copyright © 2026 ThanhNguyenVN93
