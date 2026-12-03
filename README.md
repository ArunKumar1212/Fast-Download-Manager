# Fast Download Manager

A Windows WPF download manager built with .NET 9. It supports segmented downloads, browser integration, media downloads, and native BitTorrent downloads.

## Requirements

- Windows 10 or later
- .NET 9 SDK
- Git LFS to clone the bundled `yt-dlp.exe` and `ffmpeg.exe` files

## Build

```powershell
dotnet build
```

To publish the standalone application and build the Inno Setup installer, install Inno Setup 6 and run:

```powershell
powershell -ExecutionPolicy Bypass -File .\build-installer.ps1
```

Bundled tools in `Engine\Binaries` are tracked with Git LFS and copied to build and publish output when present.
