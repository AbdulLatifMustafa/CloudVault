# Security Policy

## Source-Only Repository Guarantee

This repository contains **source code, assets, and tests only**:

- No prebuilt executables (`.exe`), libraries (`.dll`), installers, or compressed tool binaries (such as `cloudflared.exe.gz`) are committed.
- No SQLite databases (`.db`, `.db-wal`, `.db-shm`), runtime folders (`Data/`, `SQL/`, `Log/`), or personal configuration files are tracked.
- No API keys, Telegram bot tokens, encryption keys, or personal identifiers are stored in source control.

## Security Architecture Highlights

CloudVault is designed as a local-first Windows desktop application with defense-in-depth protections:

- **Authenticated Encryption (`CVEGCM01`)** — Streaming AES-256-GCM encryption with per-file random 16-byte HKDF-SHA256 salts, 96-bit derived nonces, and 16-byte authentication tags (`src/CloudVault.Infrastructure/Security/FileEncryption.cs`).
- **Threshold Secret Sharing** — Real 2-of-3 Shamir's Secret Sharing over `GF(2^8)` (`0x11B`) for master key backup and recovery (`ShamirSecretSharing.cs`).
- **OS Secret Protection** — Local credentials and keys are wrapped with Windows DPAPI (`DpapiSecretProtector.cs`) and passwords are hashed with PBKDF2 (`Pbkdf2PasswordHasher.cs`).
- **Log Sanitization** — `SqlLogSanitizer` redacts bot tokens, key/value secrets, SQL quoted literals, email addresses, and long base64/hex blobs before writing to `SQL/` or `Log/`.
- **Safe Sharing** — `LocalSmartShareService` uses 128-bit cryptographically random tokens compared in constant time, supports preview-only mode (blocking `/dl/` with HTTP `403`), and wipes decrypted temporary files on revoke, expiration, or exit.
- **No Arbitrary SQL Execution** — `SqlDiagnosticsService` exposes read-only diagnostics and safe schema exports only.

## Handling Third-Party Binaries (`cloudflared`)

For optional public tunnel sharing, CloudVault can use `cloudflared` (Cloudflare Tunnel). Because binaries are excluded from this repository:

- Running a standard build downloads the official `cloudflared-windows-amd64.exe` from Cloudflare's official GitHub release URL on demand when you enable public sharing.
- Optionally, for self-contained Release builds, you may place a gzip-compressed copy you trust at `src/CloudVault.Desktop/Assets/Tools/cloudflared.exe.gz`; the project file embeds it only if present locally (and `.gitignore` keeps it out of Git).

## Reporting a Vulnerability

Please **do not** open a public issue for security vulnerabilities.

Instead, report vulnerabilities privately through GitHub Security Advisories on this repository with:

1. A concise description of the issue and affected component/file.
2. Steps to reproduce or a proof of concept (without real user credentials).
3. Potential impact and suggested remediation (if known).

## Credential Hygiene for Contributors

Before opening a pull request, ensure you have not committed:

- Real Telegram bot tokens, `api_id` / `api_hash`, or chat IDs.
- Local `.db` / `.sqlite` files, `Data/`, `SQL/`, or `Log/` directories.
- Compiled `.exe`, `.exe.gz`, `.dll`, or `.pdb` files.
- Personal email addresses, local file paths, or real public IP addresses.
