# ATS Encoder

Make your videos much smaller without losing visible quality.

ATS Encoder is a free Windows app that shrinks MP4, MOV, M4V and MKV files, often to half their size or less. Resolution, frame rate and length stay the same. Every compressed copy is checked against the original, and a copy that fails the check is never saved. Your originals are never changed, moved or deleted.

Everything happens on your computer: no upload, no account, no watermark, no ads.

**[Download the latest version](https://github.com/mdarifulahsan/ats-encoder/releases/latest)** · Windows 10 (1809 or later) or Windows 11, 64-bit

## Features

- Add videos by drag and drop, Add files, Add folder, or right-click in File Explorer
- Four qualities (Maximum, High, Balanced, Smallest file) or a size limit such as "under 200 MB", with the estimated size shown before you start
- Pause a file or the whole queue and continue later, even after closing the app
- Change the order of the queue by dragging, with Alt+Up and Alt+Down, or by right-clicking
- Keep extra audio tracks and text subtitles, and choose the tracks for each file
- Compare the original and the copy with a slider, side by side, or only the differences, with both playing in step
- A report after each queue, a history of past jobs and CSV export
- When the queue finishes: quit, sleep, hibernate or shut down
- Optional faster compression on Intel graphics (Quick Sync)

## How it works

```mermaid
flowchart LR
    A[Read video details] --> S{Samples:<br/>worth compressing?}
    S -- No --> K[Skip: already compressed]
    S -- Yes --> B[Compress with H.264]
    B --> C{Same resolution, fps and length?<br/>Quality check passes?}
    C -- Yes --> D[Save the copy next to the original]
    C -- No --> E[Try again or report the failure]
```

The app encodes with [FFmpeg](https://ffmpeg.org) (x264) and measures each copy against its original with SSIM before saving it. A copy is named `<name> - ats-<quality>.mp4` and never overwrites an existing file.

## Building from source

You need Windows 10 or 11 (x64) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
powershell -File tools\get-ffmpeg.ps1        # the pinned FFmpeg build, checked against tools\ffmpeg.json
dotnet test src\AtsEncoder.sln                # unit tests plus end-to-end tests on generated videos
dotnet run --project src\AtsEncoder.App
```

FFmpeg isn't stored in this repository. `get-ffmpeg.ps1` downloads the exact build named in `tools/ffmpeg.json` and checks its SHA-256.

**Installer**, for a computer with no .NET or FFmpeg installed:

```
powershell -File tools\build-installer.ps1
```

This makes `artifacts\ATS-Encoder-Setup-<version>.exe`. It installs for the current user without administrator rights and updates an older version in place. Uninstalling keeps settings, history and videos.

**MSIX package**, for the Microsoft Store:

```
powershell -File tools\build-msix.ps1 -IdentityName <name> -Publisher "<CN=...>" -PublisherDisplayName "<name>"
```

The three values are the ones Partner Center shows under Product identity. The package is left unsigned, because the Store signs what you upload. Without those values the script builds a test package signed with a self-signed certificate and saves the certificate as `artifacts\ATS-Encoder-Test.cer`. Trust it once from an administrator PowerShell (`Import-Certificate artifacts\ATS-Encoder-Test.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople`), then double-click the `.msix`.

The version is typed once, in `src/Directory.Build.props`. Release notes are in `src/release-notes.json`, and a test fails if the current version has none.

## Project structure

| Path | Purpose |
|---|---|
| `src/AtsEncoder.Core/` | App logic: probing, encoding, quality check, estimates, queue, history, settings. No UI references |
| `src/AtsEncoder.App/` | The WPF app (C#, .NET 10) |
| `src/AtsEncoder.Tests/` | Unit tests and end-to-end tests with the real FFmpeg |
| `installer/` | Inno Setup script and the MSIX manifest |
| `tools/` | Scripts that fetch FFmpeg and build the installer and the MSIX, with their pinned versions |
| `update.json` | The latest version, read by the app's update check |

## Known limits

- HDR and 10-bit videos are refused, because converting them can shift the colours.
- On Windows 11 the right-click menu of the installer version is under "Show more options".

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

Releases are built from this repository by [GitHub Actions](.github/workflows/release.yml) and signed only after a maintainer approves each one. Only ATS Encoder's own files are signed: `ATSEncoder.exe`, its libraries and the installer. FFmpeg, LibVLC and .NET are included as their projects publish them.

Team roles:
- Committers and reviewers: [mdarifulahsan](https://github.com/mdarifulahsan)
- Approvers: [mdarifulahsan](https://github.com/mdarifulahsan)

Changes from anyone else come as pull requests and are reviewed by a committer before they are merged.

### Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

The only network request ATS Encoder makes is **Check for updates** in the About window, and only when you click it. It downloads [`update.json`](update.json) from GitHub and sends no identifiers. GitHub's [privacy statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement) applies to that request. Videos never leave your computer.

## Contributing

Bug reports and pull requests are welcome. Please open an issue before starting on a large change. Run `dotnet test src\AtsEncoder.sln` before sending a pull request.

To report a security problem, see [SECURITY.md](SECURITY.md).

## Licence

ATS Encoder is free software under the GNU General Public License, version 3 or (at your option) any later version. It comes with no warranty. See [LICENSE](LICENSE).

It ships FFmpeg (GPL), LibVLC and LibVLCSharp (LGPL) and other components under their own licences. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
