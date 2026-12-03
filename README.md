# Fast Download Manager

Fast Download Manager is a Windows desktop download manager built with WPF and .NET 9. It supports segmented downloads, a download queue, bandwidth limiting, media downloads, browser handoff, and native BitTorrent downloads.

## Features

- Segmented HTTP/HTTPS downloads with pause, resume, queueing, and persistent history
- Global speed limit and configurable download concurrency
- Media downloads through `yt-dlp`, with `ffmpeg` support for merging and conversion
- Native `.torrent` and `magnet:` downloads
- Chrome, Edge, and Brave integration, plus support for other Chromium-family browsers
- Dark WPF interface, system tray, download categories, search, and SHA-256 verification

## Requirements

- Windows 10 or later
- .NET 9 SDK to build from source
- Git and Git LFS to clone the bundled `yt-dlp.exe` and `ffmpeg.exe`
- Inno Setup 6 to compile the Windows installer (the build script can attempt installation with `winget`)

## Get the source

Clone with Git LFS enabled so the media tools are downloaded along with the source:

```powershell
git lfs install
git clone https://github.com/ArunKumar1212/Fast-Download-Manager.git
cd .\Fast-Download-Manager
git lfs pull
```

The two executables in `Engine\Binaries` are tracked with Git LFS. They are copied into build and publish output when present.

## Build and install

Build the app from source:

```powershell
dotnet build
```

To publish a self-contained release and compile the Inno Setup installer:

```powershell
powershell -ExecutionPolicy Bypass -File .\build-installer.ps1
```

The script publishes to `publish_standalone` and creates `Installer\FastDownloadManager_Setup.exe`. Run the installer and follow its prompts. Browser integration is an optional installer task; the app can also register browsers later from **Browser Integration**.

## Load the browser extension

The extension is provided as an unpacked Manifest V3 extension in `BrowserExtension`. Install it manually in each browser:

1. Open the extensions page:
   - Chrome: `chrome://extensions`
   - Edge: `edge://extensions`
   - Brave: `brave://extensions`
2. Turn on **Developer mode**.
3. Choose **Load unpacked** and select the repository's `BrowserExtension` folder.
4. On the extension card, copy its ID. Unpacked extensions can have an ID different from the default.
5. Start Fast Download Manager and open **Browser Integration**. Enable the browser and set **Extension ID** to the ID shown by that browser, then choose **Save & Register**.
6. Reload or restart the browser. Open the extension's toolbar popup and enable **Hand off new downloads**.

Keep the desktop app installed and allow it to register the Native Messaging host. The extension hands supported downloads to the app through the local bridge, with Native Messaging available to wake the app when needed. The extension is not currently published in browser extension stores; use **Load unpacked** for local installation.

## Use the app

- Paste a direct HTTP/HTTPS URL into the top bar and select **Add Download**.
- Use **Grab Video / Stream** for supported media pages or stream URLs.
- Paste a `magnet:` link, open a `.torrent` file with **Open .torrent**, or drop a `.torrent` file onto the window.
- Use the browser overlay or extension handoff after enabling integration as described above.

## Troubleshooting

- If the extension does not hand off downloads, confirm **Hand off new downloads** is enabled and that the registered Extension ID matches the ID shown on the browser's extension card.
- If media formats cannot be merged, confirm that Git LFS downloaded `Engine\Binaries\ffmpeg.exe`.
- If the app does not build, restore the .NET dependencies with `dotnet restore`, then run `dotnet build` again.
