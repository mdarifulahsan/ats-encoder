# Third-party notices

ATS Encoder includes the components below. The FFmpeg and LibVLC licence texts are installed with the app in the `licenses` folder, and the app lists all of them under About → Licences and third-party notices.

## FFmpeg

- **What:** `ffmpeg.exe` and `ffprobe.exe`, run as separate programs for compression, probing and the quality check
- **Build:** the version, build and SHA-256 hashes are pinned in [`tools/ffmpeg.json`](tools/ffmpeg.json) (gyan.dev "release essentials" build)
- **Licence:** GNU General Public License, version 3 or later. The build includes x264 and other GPL libraries.
- **Source code:** FFmpeg: https://github.com/FFmpeg/FFmpeg (the tag named in `tools/ffmpeg.json`). The build and the libraries it includes: https://www.gyan.dev/ffmpeg/builds/. Each GitHub Release of ATS Encoder links to the corresponding source for the FFmpeg it ships.

## LibVLC

- **What:** the preview player, loaded from separate DLLs in the app's `libvlc` folder, which can be replaced
- **Version:** 3.0.24 (NuGet package `VideoLAN.LibVLC.Windows`)
- **Licence:** GNU Lesser General Public License, version 2.1 or later
- **Source code:** https://download.videolan.org/pub/videolan/vlc/3.0.24/

## LibVLCSharp

- **Version:** 3.10.2
- **Licence:** GNU Lesser General Public License, version 2.1 or later
- **Source code:** https://code.videolan.org/videolan/LibVLCSharp

## Microsoft.Data.Sqlite and SQLite

- **What:** the History database
- **Licences:** Microsoft.Data.Sqlite: MIT. SQLitePCLRaw: Apache License 2.0. SQLite: public domain.
- **Source code:** https://github.com/dotnet/efcore, https://github.com/ericsink/SQLitePCL.raw, https://sqlite.org

## .NET

- **What:** the .NET 10 runtime and libraries, included in the installer
- **Licence:** MIT
- **Source code:** https://github.com/dotnet/runtime, https://github.com/dotnet/wpf
