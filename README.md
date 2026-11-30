<p align="center">
  <img src="branding/logo.svg" width="96" alt="Ricochet FTP logo" />
</p>

<h1 align="center">Ricochet FTP</h1>

<p align="center">A fast, good-looking file transfer client for Windows. FTP, FTPS, SFTP, WebDAV and S3 in one place, with no account to sign up for.</p>

---

## Features

- **Every common protocol:** FTP, explicit FTPES and implicit FTPS, SFTP with password or private key, WebDAV (Nextcloud, ownCloud, IIS, Apache) and S3-compatible storage (AWS, Cloudflare R2, Backblaze B2, MinIO, Wasabi).
- **Site manager:** search, filter by protocol, group sites, and import every site from FileZilla in one click.
- **Drag and drop:** drop files or folders from Explorer to upload them, or drag files out to Explorer.
- **Transfer queue:**
  - several transfers at once (1 to 10)
  - pause, resume and retry
  - automatic retries when a connection drops, picking up where the transfer stopped
  - a choice for files that already exist: overwrite, overwrite if newer, resume, keep both, or skip
- **Edit in place:** open a remote file in its usual app, and every save is uploaded back.
- **Folder compare and sync:**
  - preview exactly what will be copied or deleted before anything happens
  - one-way copy or mirror, in either direction
  - local deletes go to the Recycle Bin
- **Secure by default:**
  - passwords live in Windows Credential Manager, never in Ricochet's own files
  - SSH host keys and self-signed certificates are pinned the first time you connect
  - a changed key stops the connection with a warning
- **Keeps itself current:** the installed app updates itself from GitHub Releases.

## Install

Download `RicochetFTP-win-x64-Setup.exe` (or the `arm64` build) from [Releases](https://github.com/LuciRift/Ricochet-FTP-Client/releases). It installs per user, so you don't need administrator rights. A portable zip is there too, but the portable copy can't update itself.

The builds aren't code-signed yet, so the first time you run Setup, Windows SmartScreen will ask you to confirm.

## Keyboard

| Keys | Does |
| --- | --- |
| Ctrl+N | New site |
| Ctrl+L | Go to a folder by typing its path |
| F5 | Refresh the folder |
| F2 | Rename |
| Del | Delete |
| Backspace | Up one folder |
| Enter or double-click | Open a folder, or edit a file |

## Build from source

You only need the [.NET 10 SDK](https://dotnet.microsoft.com/download). Visual Studio isn't required.

```powershell
dotnet build Ricochet.Ftp.slnx -c Release -p:Platform=x64
dotnet run --project src/Ricochet.Ftp -c Release -p:Platform=x64
dotnet test tests/Ricochet.Ftp.Core.Tests
```

To build the installer and portable zip into `publish/installer/<rid>/`:

```powershell
./build-installer.ps1 -Runtime win-x64 -Version 1.0.0
```

The FTP integration tests run against a scratch server of your own. To enable them, set `RICOCHET_FTP_IT=host:port:user:password` before running `dotnet test`. They write and then delete a temporary folder in the server's root.

## Layout

| Path | What it is |
| --- | --- |
| `src/Ricochet.Ftp.Core` | Protocol adapters, transfer queue, sync, FileZilla import, site and credential storage. Plain .NET with no UI. |
| `src/Ricochet.Ftp` | The WinUI 3 app: views, view models and the design system (`Themes/`). |
| `tests/Ricochet.Ftp.Core.Tests` | xUnit tests, run against an in-memory server and optionally a real FTP server. |
| `branding/` | Logo source (SVG) and the script that renders the app icons. |

## Where your data lives

- **Sites, settings and trusted hosts:** `%LOCALAPPDATA%\LuciRift\RicochetFTP`
- **Passwords:** Windows Credential Manager, under `Ricochet.Ftp/site/…`
- **Logs:** the `logs` folder in the data folder, kept for a week. Passwords are never logged.

## Licence

MIT. See [LICENSE](LICENSE). The bundled fonts (Archivo, Geist, Geist Mono) are under the SIL Open Font License, and the libraries are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
