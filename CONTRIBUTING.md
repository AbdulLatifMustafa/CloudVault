# Contributing to CloudVault

Thank you for contributing to **CloudVault**!

## Development Prerequisites

- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Git

## Getting Started

```powershell
git clone https://github.com/AbdulLatifMustafa/CloudVault.git
cd CloudVault
dotnet restore CloudVault.slnx
dotnet test CloudVault.slnx
```

## Project Layout

- `src/CloudVault.Domain` — Entities, value objects, contracts, and shared domain models.
- `src/CloudVault.Application` — Application services (file management, session, one-time codes, tray/startup logic).
- `src/CloudVault.Infrastructure` — SQLite/EF Core persistence, encryption, Shamir secret sharing, Telegram storage provider, and embedded streaming share server.
- `src/CloudVault.Desktop` — WPF UI (MVVM via `CommunityToolkit.Mvvm`), themes, and EN/AR localization.
- `tests/CloudVault.Tests` — xUnit unit and integration tests.

## Pull Request Guidelines

1. Keep changes focused and follow existing `.editorconfig` and analyzer rules (`Directory.Build.props`).
2. Add or update unit tests in `tests/CloudVault.Tests` for behavioral changes.
3. Run `dotnet test CloudVault.slnx` and verify all tests pass before opening a PR.
4. Preserve both English (`Strings.en-US.xaml`) and Arabic (`Strings.ar-EG.xaml`) localization resources when modifying UI strings.
5. **Never commit secrets, real tokens, databases, personal data, or compiled binaries (`.exe`, `.exe.gz`, `.dll`).**
