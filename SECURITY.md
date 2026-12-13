# Security Policy

## Supported Versions

SkyVault is built on **.NET 10 LTS** and WinUI 3 for Windows 10/11 (`x64`). Security fixes are provided for the latest release series:

| Version | Supported |
| :--- | :---: |
| `1.1.x` (Latest) | :white_check_mark: |
| `< 1.1.0` | :x: |

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues.**

If you discover a security issue in SkyVault (such as token leakage, update verification bypass, command injection, or data-loss vulnerabilities), please report it privately using **GitHub Security Advisories**:

- Private report link: https://github.com/WardanaID/skyvault/security/advisories/new

Please include as much of the following information as possible to help us reproduce and resolve the issue quickly:

- SkyVault version and Windows OS build
- Component affected (OAuth/Rclone token vault, auto-updater, staging/cleanup, Drive Explorer, etc.)
- Step-by-step reproduction instructions or proof-of-concept
- Potential impact assessment and any suggested remediation

### Response Timeline

- **Initial acknowledgment:** within 72 hours
- **Triage & severity assessment:** within 7 days
- **Fix & coordinated disclosure:** prioritized based on severity; a patched release and advisory will be published once verified

## Security Architecture & Controls

SkyVault is a local-first desktop application with zero third-party telemetry servers. Key built-in security and data-integrity safeguards include:

1. **Encrypted Credential & OAuth Token Storage (Windows DPAPI)**
   - Custom OAuth client credentials (`oauth_client.dpapi`), per-account OAuth access/refresh tokens (`Tokens\<accountId>\*.dpapi`), and 1-Click Rclone vault tokens (`rclone_vault.dpapi`) are encrypted at rest using **Windows DPAPI (`DataProtectionScope.CurrentUser`)** with application-specific entropy.
   - Legacy plaintext token files from earlier versions are transparently migrated to encrypted `.dpapi` storage and wiped on startup/access.
   - Ephemeral Rclone config files needed for subprocess operations are scoped to the current Windows user, hidden, and zero-overwritten before deletion immediately after process exit.

2. **Strict Fail-Closed Auto-Update Verification (`SHA-256`)**
   - In-app updates strictly require HTTPS download URLs, a valid Windows PE (`MZ`) header, and a mandatory `SHA256SUMS.txt` release manifest.
   - If the checksum manifest is missing, unreachable, omits the installer entry, or fails constant-time `SHA-256` verification, the update is **aborted (fail-closed)** and partial files are deleted immediately.

3. **Zero-Data-Loss Deletion & Staging Guards**
   - **Mandatory Live Verification:** Freeing memory card space unconditionally verifies byte size, non-trashed status, and exact `MD5` checksum live against Google Drive servers right before deleting any local file. Network errors or verification mismatches fail closed and preserve local files.
   - **Staging Buffer Protection on Cancel:** Cancelling an upload job never blindly deletes Quick Offload staging files when the original SD card source is absent or modified; staging writes are atomic (`.part` -> verified rename) and only cleaned after verified cloud upload or confirmed intact source.

4. **Local Data Boundary**
   - Catalog indexes, MD5 caches, and settings are stored locally under `%LocalAppData%\SkyVault\`.
   - External network traffic is restricted to Google APIs (`googleapis.com` / `googleusercontent.com`), GitHub Releases (`api.github.com` / `github.com`), official Rclone downloads (only if bundled `rclone.exe` is missing), and optional reverse geocoding / map tiles.

## Out of Scope

- Attacks requiring physical access to an unlocked Windows session running under the same user account (standard Windows DPAPI `CurrentUser` threat model).
- Vulnerabilities in upstream dependencies already disclosed upstream unless SkyVault pins an unpatched vulnerable version.
