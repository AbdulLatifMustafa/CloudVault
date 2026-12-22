<div align="center">

<img src="src/CloudVault.Desktop/Assets/Artwork/app_icon.png" alt="CloudVault Logo" width="108" />

# CloudVault

**Local-first, encrypted Windows desktop cloud vault powered by Telegram Bot API storage.**

[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4?style=flat-square&logo=windows)](https://dotnet.microsoft.com/)
[![.NET](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Encryption](https://img.shields.io/badge/encryption-AES--256--GCM%20%2B%20Shamir%202--of--3-0F766E?style=flat-square)](SECURITY.md)
[![Version](https://img.shields.io/badge/version-3.0.0-2563EB?style=flat-square)](src/CloudVault.Desktop/CloudVault.Desktop.csproj)
[![License](https://img.shields.io/badge/license-MIT-green?style=flat-square)](LICENSE)
[![Source Only](https://img.shields.io/badge/repo-source--only%20(no%20binaries)-informational?style=flat-square)](SECURITY.md)

</div>

---

## Overview

**CloudVault** is a local-first Windows desktop application (`.NET 10` / WPF) that organizes, encrypts, backs up, and shares your files using your own Telegram Bot API backend — with zero external cloud servers required for metadata or key management.

All metadata lives locally in SQLite (with WAL-safe backups and read-only diagnostics), credentials are protected with Windows DPAPI, and files can be encrypted client-side with streaming **AES-256-GCM** before leaving your PC.

> [!NOTE]
> This repository is strictly **source-code only**. Precompiled binaries (`.exe`, `.dll`, `.exe.gz`), local databases (`.db`, `.sqlite`), runtime folders (`Data/`, `SQL/`, `Log/`), and secrets are excluded via [`.gitignore`](.gitignore).

---

## Key Features

### Security & Cryptography
- **Streaming AES-256-GCM Encryption (`CVEGCM01`)** — Per-file random 16-byte HKDF-SHA256 salt, 96-bit derived nonce, 1 MiB chunking, and 16-byte authentication tag verification.
- **2-of-3 Shamir's Secret Sharing** — Real `GF(2^8)` threshold splitting (`0x11B` polynomial) with SHA-256 share checksums for master key backup and recovery.
- **Windows DPAPI & PBKDF2** — Local bot tokens, chat IDs, and keys are DPAPI-protected; passwords are hashed with PBKDF2.
- **App Lock & One-Time Codes** — Built-in lock overlay, device presence checks, and local authentication flow.
- **Automated Log Redaction** — `SqlLogSanitizer` strips bot tokens, passwords, quoted SQL literals, emails, and long base64/hex blobs before writing diagnostics.

### Storage & Sync
- **Direct Telegram Bot API Provider** — Standard Bot API limits (`50 MB` upload / `20 MB` download) or custom/self-hosted `telegram-bot-api` endpoint support (up to `~2 GB`).
- **Resilient Transfers** — HTTP `429` `retry_after` backoff, cancellation, bandwidth management, and SHA-256 integrity checks on download.
- **Manifest Sync & Recovery** — Telegram pairing, manifest backup/sync, and automated recovery auditing.

### Zero-Admin Smart Sharing
- **Embedded HTTP/1.1 Streaming Server** — Streams video, audio, images, PDFs, and text directly in any browser with `HTTP 206` Range seeking.
- **Preview-Only Protection** — Optional preview-only links block `/dl/` downloads (`HTTP 403`).
- **Cryptographic Share Tokens** — 128-bit random tokens compared in constant time; temporary decrypted files are wiped on revoke, expiration, or exit.
- **Optional Cloudflare Tunnel** — Supports `cloudflared` quick tunnels (`trycloudflare.com`) on demand without bundling binaries in this repository.

### Desktop Experience & Diagnostics
- **Bilingual UI (EN / AR)** — English (`en-US`) and Egyptian Arabic (`ar-EG`) with RTL directional styling, plus Light & Dark themes.
- **System Tray & Startup** — Native tray icon, deduplicated transfer notifications, single-instance guard, and optional start-with-Windows minimized mode.
- **Local-First SQL Diagnostics** — Portable directory layout (`Data/`, `SQL/`, `Log/`), daily log rotation, slow-query monitoring, WAL-safe automatic/manual backups, and safe schema exports.

---

## Architecture

CloudVault follows a clean layered solution (`CloudVault.slnx`):

```mermaid
flowchart TB
    Desktop["CloudVault.Desktop (WPF / MVVM / EN & AR UI)"]
    App["CloudVault.Application (File, Session, Tray & OTP Services)"]
    Infra["CloudVault.Infrastructure (EF Core SQLite, Crypto, Telegram, SmartShare)"]
    Domain["CloudVault.Domain (Entities, Contracts, Value Objects, Result)"]

    Desktop --> App
    Desktop --> Infra
    Desktop --> Domain
    Infra --> App
    Infra --> Domain
    App --> Domain
```

| Project | Target | Responsibility |
| --- | --- | --- |
| `src/CloudVault.Domain` | `net10.0` | Entities, value objects, contracts, `Result<T>`, classification rules |
| `src/CloudVault.Application` | `net10.0` | File manager, session, one-time codes, tray & startup coordination logic |
| `src/CloudVault.Infrastructure` | `net10.0` | SQLite/EF Core, AES-256-GCM, Shamir SSS, DPAPI, Telegram API, HTTP share server |
| `src/CloudVault.Desktop` | `net10.0-windows` | WPF UI, `CommunityToolkit.Mvvm` view models, themes, artwork, EN/AR localization |
| `tests/CloudVault.Tests` | `net10.0` | xUnit unit, security, SQL diagnostic, concurrency, and recovery tests |

---

## Getting Started

### Prerequisites
- **Windows 10/11 (x64)**
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**
- Your own Telegram Bot token & target chat/channel ID (entered locally in the app UI — never committed to files)

### Build & Run

```powershell
git clone https://github.com/AbdulLatifMustafa/CloudVault.git
cd CloudVault

dotnet restore CloudVault.slnx
dotnet build CloudVault.slnx -c Release
dotnet run --project src/CloudVault.Desktop/CloudVault.Desktop.csproj
```

### Run Tests

```powershell
dotnet test CloudVault.slnx
```

### Optional: Self-Contained Single-File Publish

```powershell
dotnet publish src/CloudVault.Desktop/CloudVault.Desktop.csproj -p:PublishProfile=FinalSingleFile
```

> [!TIP]
> **About `cloudflared` (Optional Public Sharing Tunnel)**
> No binaries are included in this repository. When running a standard build, CloudVault downloads the official `cloudflared-windows-amd64.exe` from Cloudflare's official release URL only if you activate public tunnel sharing. If you want to embed it locally during your own Release build, place a gzip-compressed copy at `src/CloudVault.Desktop/Assets/Tools/cloudflared.exe.gz` (it remains git-ignored).

---

## Local Data Layout

At runtime, CloudVault stores data in portable folders alongside the executable (falling back to `%LOCALAPPDATA%\CloudVault` if the directory is read-only):

- `Data/` — `cloudvault.db` (SQLite), DPAPI-protected keys/credentials, `preferences.json`, and `temp/`
- `Log/` — Operational application logs
- `SQL/` — Categorized SQL logs (`Queries`, `Performance`, `Errors`), WAL-safe backups (`Automatic`, `Manual`), exports, and diagnostic reports

All three directories are strictly excluded in [`.gitignore`](.gitignore).

---

## Security & Privacy

See [`SECURITY.md`](SECURITY.md) for the full security policy, cryptographic design summary, and vulnerability reporting instructions.

---

## Contributing

Contributions are welcome! Please review [`CONTRIBUTING.md`](CONTRIBUTING.md) and [`CODE_OF_CONDUCT.md`](CODE_OF_CONDUCT.md) before submitting pull requests.

---

## Support and Sponsorship

Contributions and sponsorships to support ongoing maintenance can be directed to:

| Channel / Gateway | Address / ID | Network |
| --- | --- | --- |
| USDT | `TTRtrJg18D6uDjZvb1SsmmQLiP2LzzB37u` | TRC20 (TRON) |
| Binance Pay ID | `457882565` | Binance |

---

## License

Licensed under the [MIT License](LICENSE).
