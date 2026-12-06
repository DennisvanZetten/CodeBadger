# CodeBadger

CodeBadger is an app for managing repositories, coding agents, MCP servers, skills, and Git workflows. It is built with .NET MAUI Blazor Hybrid and MudBlazor. Windows releases are packaged as MSIX and signed with a stable self-signed certificate. An Apple Silicon Mac Catalyst build is also available for internal testing.

## Publishing an internal test release

Use **Actions → Prepare and publish release → Run workflow**. Choose the branch to release, enter a new three-part version such as `1.2.0`, and optionally provide release notes. If notes are left blank, GitHub generates them from commits since the previous release. The workflow also compares the code with the previous version tag and adds functional change notes to the release. Add the optional `RELEASE_NOTES_AI_API_KEY` Actions secret to generate a user-facing summary with OpenAI; without it (or if the AI request fails), the workflow lists the commits and changed files instead. The workflow checks that the branch exists and the version is newer than existing version tags, then builds both platforms. It creates and pushes the `v1.2.0` tag only after both builds succeed, and publishes a GitHub prerelease with the assets and notes.

The Windows job builds and signs the MSIX and produces `CodeBadger-Setup.zip` containing the installer, public certificate, and Windows App Runtime dependency. The Mac job produces an Apple Silicon `.app` zip for internal testing. This internal Mac build is unsandboxed so its opt-in updater can replace the app in `~/Applications`; it has broad local file and process access and is not signed or notarized for public distribution. Install it manually in your user `Applications` folder the first time. The Mac updater is for internal tests only.

The Windows build requires the repository Actions secrets `CODE_SIGNING_PFX_BASE64` and `CODE_SIGNING_PFX_PASSWORD` described below. If either is missing, the workflow will fail and will not create the release tag.

Create one stable self-signed certificate for all releases. Run this once in PowerShell on Windows:

```powershell
./installer/New-SigningCertificate.ps1
```

Run this script once before making a release commit. It creates the public certificate at `Platforms/Windows/CodeBadger.cer` and keeps the private PFX at `%USERPROFILE%\CodeBadgerSigning\CodeBadger-signing.pfx`. Review and commit only the public `.cer` file; never commit or share the PFX. Keep the PFX and its password private and securely backed up. Upload its base64-encoded contents and PFX password as repository Actions secrets named `CODE_SIGNING_PFX_BASE64` and `CODE_SIGNING_PFX_PASSWORD` (Repository Settings → Secrets and variables → Actions → New repository secret). To copy a base64 value without line breaks, run:

```powershell
[Convert]::ToBase64String([IO.File]::ReadAllBytes("$env:USERPROFILE\CodeBadgerSigning\CodeBadger-signing.pfx")) | Set-Clipboard
```

Commit `Platforms/Windows/CodeBadger.cer` before starting a release. The build verifies that it matches the PFX and the manifest's publisher identity.

When the workflow succeeds, open **Releases** to review the prerelease assets and notes. The Windows setup zip can be installed using `powershell -ExecutionPolicy Bypass -File .\Install-CodeBadger.ps1` after extracting it. These releases are marked prerelease and are intended for internal testing. Do not distribute the Mac artifact to customers until Mac Release behavior is validated and Apple signing/notarization is configured.

**Migration note:** previous local builds used temporary certificates. Install the first GitHub release manually from its setup ZIP. That release pins the permanent signing certificate; future versions can then be offered in-app.

## Mac Catalyst internal test build

Download the Apple Silicon Mac artifact from the Assets section of an internal GitHub prerelease. On first install, move `CodeBadger.app` into `~/Applications` (the Applications folder in your home directory) and open it. The internal release build is unsandboxed so repository access, installed command-line tools, and its in-app updater can work. It therefore has broad access to your files and processes. It is unsigned and not notarized; macOS may require you to approve opening it. Use it only for internal testing, not public distribution.

When CodeBadger finds a newer internal prerelease, the main window shows an update banner. Choose **Install update** to download the Mac artifact, quit CodeBadger, replace it in `~/Applications`, and relaunch. The updater supports the app installed in that folder; if an update fails, install the downloaded artifact manually. Mac Release behavior is still being validated, so keep important work backed up.

For local development, the Mac Catalyst target also supports Debug builds with Xcode and the .NET MAUI workload. Debug builds do not enable the App Sandbox, so CodeBadger can access selected repositories, user agent configuration, and installed command-line tools (`git`, `gh`, `az`, and AI agents). Normal Release builds retain sandboxed entitlements for Mac App Store compatibility; the internal CI release explicitly uses the unsandboxed Debug entitlements and must not be treated as a public release.

Select the repository folder with the native folder picker when opening a repository or choosing a clone/create destination. The app adds common Homebrew, npm, Node, and agent install folders to its process `PATH`; if a tool is installed elsewhere, launch CodeBadger from a shell whose `PATH` includes it.

Use the terminal icon on a repository tab to open Terminal.app in that repository and launch its configured agent. This opens a normal external zsh session; terminal input/output is not embedded in CodeBadger.

Build from a Mac with:

```bash
dotnet workload install maui
dotnet build CodeBadger.csproj -f net10.0-maccatalyst -c Debug
```

The Windows AppContainer sandbox and Windows Terminal remain Windows-only. Automatic updates are supported for Windows releases and internal Mac test builds; Mac updates are not enabled for public/distribution builds.

## Local Windows build

### OpenCode sandbox modes

Sandbox mode is selected from the **reviewed file selection**, not the size of excluded
repository content. At or below the configured per-file and total limits, files are copied
and changes remain subject to review. Exceeding either size limit selects direct mode.
Entry/depth limits and unsafe paths are safety errors, not triggers for direct mode.

Direct mode currently supports **editing existing selected files only**. Changes are immediate;
there is no review copy. Creation, deletion, rename and atomic-replacement saves are blocked.
Unselected files do not receive access. Symlinks, junctions, hardlinks and unsupported ACLs
are refused. It requires system-installed PowerShell 7 and Windows support for FSCTL process
mitigation; unsupported systems fail closed. Direct mode does not add MCP or provider compatibility.

Large selections use a **listenerless SDK chat** in CodeBadger, not the OpenCode TUI.
Small selections retain the existing OpenCode terminal. The app includes a pinned SDK 2.3.2 /
Node 24.11.0 runtime archive built by `installer/Build-SandboxSdk.ps1`; its archive and Node
hashes are checked before repository access is granted. No SDK download or dependency
installation occurs at sandbox startup. The initial local build needs npm/network access to
prepare this generated archive. Release builds package it in the signed MSIX.

The chat uses a separate AppContainer-authenticated pipe for bounded prompts, answers and
tool status. Provider requests still use the existing host-owned approval/key broker.
Shell execution is denied in direct chat; existing selected files can be edited immediately.
Live Bonzai requests, MCP integration and installed-MSIX behavior have not been validated
by the synthetic tests; the provider compatibility limits still apply.

Run `tests/SandboxLpacSdkProbe.ps1 -Prompt -Edit -Runner` to test the packaged runtime,
two chat prompts, fake provider completion, direct file editing and stop/ACL cleanup.
Run `tests/SandboxDirectRepository.ps1` for isolation, thresholds and crash/recovery checks.

A less-privileged AppContainer (LPAC) opts out of broad ALL APPLICATION PACKAGES access.
A separate host guardian holds file/directory handles and journals the original DACL and
integrity labels before grants. On stop or host termination it stops all sandbox descendants,
removes access and verifies restoration. Windows may update ACL auto-inheritance bookkeeping;
the original access rules, ACE inheritance flags and protection remain unchanged. Concurrent
ACL edits are not overwritten: the sandbox ACE is removed, recovery is reported as incomplete,
and the journal is retained. Pending journals must recover before another direct session.
Only one direct session per CodeBadger recovery directory is supported.

**Recovery limitation:** ACLs are persistent, not a kernel-managed expiring lease. Simultaneous
guardian/host termination or power loss leaves journals for recovery at the next app startup;
immediate ACL restoration during a machine outage cannot be guaranteed. Direct mode is not a
solution when that stronger guarantee is required. As with AppContainer generally, Windows
runtime resources and the sandbox's own profile remain accessible; this is not a literal
filesystem containing only the repository.

For a local build using the existing long-term PFX and password:

```powershell
./installer/Build-Installer.ps1 `
  -Version "1.0.1" `
  -CertificatePath "$env:USERPROFILE\CodeBadgerSigning\CodeBadger-signing.pfx" `
  -CertificatePassword ([Net.NetworkCredential]::new("", (Read-Host "PFX password" -AsSecureString)).Password)
```

The package is signed with a self-signed certificate. Windows customers must explicitly trust its public certificate; the certificate is not a publicly trusted commercial code-signing identity. The first signed release must be downloaded and installed manually; subsequent releases can be offered from inside that release of the app.
