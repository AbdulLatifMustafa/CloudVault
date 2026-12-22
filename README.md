<div align="center">

<img src="src/CloudVault.Desktop/Assets/Artwork/app_icon.png" alt="CloudVault Logo" width="108" />

# CloudVault

**Local-first, encrypted Windows desktop cloud vault powered by Telegram Bot API storage.**

[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4?style=flat-square&logo=windows)](https://dotnet.microsoft.com/)
[![.NET](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Encryption](https://img.shields.io/badge/encryption-AES--256--GCM%20%2B%20Shamir%202--of--3-0F766E?style=flat-square)](SECURITY.md)
[![Version](https://img.shields.io/badge/version-3.0.0-2563EB?style=flat-square)](src/CloudVault.Desktop/CloudVault.Desktop.csproj)
[![License](https://img.shields.io/badge/license-MIT-green?style=flat-square)](LICENSE)

</div>

---

## Overview

In an era where personal archives and operational data are increasingly concentrated on third-party clouds — exposing users to breaches, opaque data policies, vendor lock-in, and recurring storage fees — **CloudVault** takes a local-first, user-sovereign approach:

> **Your encryption keys, index database, and cryptographic control remain on your machine. Only opaque, optionally encrypted payloads leave your PC to your own Telegram Bot API storage backend.**

Built on **.NET 10 / WPF** for **Windows 10/11 (x64)**, CloudVault eliminates intermediate cloud servers for metadata, key custody, and file sharing.

---

## How CloudVault Protects Your Data

CloudVault applies a **defense-in-depth** security model across encryption, key custody, local storage, logging, and sharing:

### 1. Client-Side Authenticated Encryption (`CVEGCM01`)
Files encrypted before upload use a streaming **AES-256-GCM** envelope format with per-file key derivation (`HKDF-SHA256`) and chunk-level authentication:

| Field | Size | Description |
| --- | --- | --- |
| Magic Header | `8 bytes` | ASCII signature `CVEGCM01` |
| Original Length | `8 bytes` | Plaintext size (`int64`, little-endian) |
| Chunk Size | `4 bytes` | Stream chunk size (`uint32` LE, default `1 MiB`) |
| HKDF Salt | `16 bytes` | Cryptographically random per-file salt |
| Base Nonce | `12 bytes` | Random 96-bit base nonce (derived per chunk index) |
| Payload Chunks | Variable | `[4-byte length][ciphertext][16-byte GCM auth tag]` |

- Each chunk binds its index via Associated Authenticated Data (AAD), preventing silent truncation, reordering, or tampering.
- Remote objects use opaque filenames so original file names and folder structures stay strictly in your local SQLite catalog.
- Downloads verify plaintext **SHA-256** integrity digests before finalizing.

### 2. Threshold Key Recovery (`Shamir 2-of-3`)
Master key recovery implements real **Shamir's Secret Sharing over `GF(2^8)`** using the AES irreducible polynomial (`x⁸ + x⁴ + x³ + x + 1`, `0x11B`) and generator `0x03`:
- Splits the 32-byte master key into **3 independent shares** (`CVS1`-encoded with a 4-byte SHA-256 checksum to catch transcription errors immediately).
- Any **2 shares** reconstruct the exact master key via Lagrange interpolation; any **single share** reveals zero information about the key.

### 3. OS-Bound Local Credential Protection
- Bot tokens, chat IDs, and local key material are wrapped using **Windows DPAPI** (`DpapiSecretProtector`), bound to the current Windows user context.
- Local account passwords are hashed with **PBKDF2** (`Pbkdf2PasswordHasher`), never persisted in plaintext.
- Includes an integrated **App Lock overlay**, device presence checks, and one-time verification codes.

### 4. Automated Diagnostic Log Redaction (`SqlLogSanitizer`)
Before any entry is written to `SQL/` or `Log/`, `SqlLogSanitizer` deterministically redacts:
- Telegram bot token patterns
- `key=value` / `key: value` credential pairs (`password`, `token`, `secret`, `apikey`, `masterkey`, etc.)
- Single-quoted SQL string literals
- Email addresses
- High-length base64/hex blobs (`>= 44` chars)

### 5. Controlled, Ephemeral Smart Sharing (`LocalSmartShareService`)
- Embedded zero-admin **HTTP/1.1** streaming server (`TcpListener`) with **`HTTP 206` Range** seeking for video, audio, images, PDFs, and text.
- **Preview-Only mode** serves inline playback while rejecting `/dl/` download requests with **`HTTP 403`**.
- Share URLs use **128-bit cryptographically random tokens** compared in **constant time** to mitigate timing attacks.
- Decrypted temporary share files are wiped automatically on link revocation, expiration, or application exit.
- Optional public reachability is supported on demand via `cloudflared` quick tunnels (`trycloudflare.com`).

---

## Key Features

- **Direct Telegram Bot API Backend** — Works with the standard Bot API (`50 MB` upload / `20 MB` download per file) or a self-hosted `telegram-bot-api` endpoint (up to `~2 GB`).
- **Resilient Transfer Engine** — HTTP `429` `retry_after` backoff, cancellation, bandwidth throttling, progress tracking, and SHA-256 verification.
- **Manifest Sync & Recovery Auditing** — Telegram pairing, manifest backup/sync, and automated recovery consistency checks.
- **Read-Only SQL Diagnostics & WAL-Safe Backups** — Daily log rotation (`Queries`, `Performance`, `Errors`), slow-query detection, automatic/manual WAL-safe SQLite backups, and safe schema exports with **no arbitrary SQL execution**.
- **Bilingual Desktop UX** — English (`en-US`) and Arabic (`ar-EG`) with RTL directional layout, Light & Dark themes, native System Tray icon, single-instance guard, deduplicated notifications, and optional start-with-Windows minimized mode.

---

## Operational Workflow

1. **Initialize Local Vault** — Launch CloudVault on Windows 10/11 and configure your local lock credentials (stored as PBKDF2 hashes).
2. **Connect Your Storage Bot** — Create your own Telegram bot via `@BotFather`, then enter the bot token and target chat/channel ID in the app UI (encrypted locally via Windows DPAPI).
3. **Back Up Recovery Shares** — Generate and store your `Shamir 2-of-3` recovery share outside the device before uploading critical files.
4. **Encrypt & Upload** — Organize files into local folders and upload with streaming `AES-256-GCM` encryption enabled.
5. **Share Safely (Optional)** — Generate time-limited or preview-only share links over your LAN, or enable an on-demand `cloudflared` tunnel for external access, and revoke at any time.
6. **Monitor & Maintain** — Review transfer history, slow-query diagnostics, and WAL-safe SQLite backups from the built-in diagnostics panel.

---

## Engineering Trade-Offs & Limitations

Being transparent about constraints is essential in security-focused software:

- **Bot API File Limits:** Standard `api.telegram.org` enforces **`50 MB` upload / `20 MB` download** per file. Larger files (`~2 GB`) require pointing CloudVault to your own self-hosted `telegram-bot-api` instance.
- **Availability of Share Links:** Local smart-share links require the host PC and CloudVault process to remain running for the duration of the share; external access requires the optional `cloudflared` tunnel.
- **Zero-Custody Responsibility:** CloudVault intentionally holds no copy of your encryption keys on any remote server. Losing both your Windows DPAPI context/device **and** your recovery share makes encrypted archives permanently unrecoverable.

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
- Your own Telegram Bot token and target chat/channel ID (configured locally inside the app UI)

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
> **Optional `cloudflared` Tunnel Engine**
> When you enable public tunnel sharing in a standard build, CloudVault downloads the official `cloudflared-windows-amd64.exe` from Cloudflare's official release URL on demand. For offline Release builds, you may place a gzip-compressed copy you trust at `src/CloudVault.Desktop/Assets/Tools/cloudflared.exe.gz` (ignored by Git).

---

## Local Data Layout

At runtime, CloudVault stores all state in portable directories alongside the executable (falling back to `%LOCALAPPDATA%\CloudVault` on read-only paths):

| Directory | Contents |
| --- | --- |
| `Data/` | `cloudvault.db` (SQLite catalog), DPAPI-protected keys/credentials, `preferences.json`, and `temp/` |
| `SQL/` | Categorized SQL logs (`Queries`, `Performance`, `Errors`), WAL-safe backups (`Automatic`, `Manual`), exports, and reports |
| `Log/` | Sanitized operational application logs |

---

## Security & Privacy

See [`SECURITY.md`](SECURITY.md) for the security policy, threat-model notes, and vulnerability reporting instructions.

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
