<div align="center">

<img src="docs/logo.png" alt="AWX Downloader logo" width="128" height="128">

# AWX Downloader

**A fast, modern download manager for Windows** 🚀

*Parallel connections · Resume anything · Browser capture · Video streams · Dark mode*

![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0F766E?style=for-the-badge&logo=windows11&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![Tests](https://img.shields.io/badge/tests-108%20passing-2DD4BF?style=for-the-badge)
![Version](https://img.shields.io/badge/version-1.1.0-F59E0B?style=for-the-badge)
![Languages](https://img.shields.io/badge/languages-EN%20%7C%20ES%20%7C%20FR-1F242B?style=for-the-badge)

[Features](#-features) • [Quick start](#-quick-start) • [Browser extension](#-browser-extension) • [How it works](#%EF%B8%8F-how-it-works) • [Good to know](#%EF%B8%8F-good-to-know)

<br>

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/screenshot-light.png">
  <img src="docs/screenshot-dark.png" alt="AWX Downloader main window showing finished, paused and queued downloads" width="900">
</picture>

</div>

<br>

## ✨ Highlights

- ⚡ **Faster downloads.** Each file is split into parts fetched over several connections at once.
- 🔄 **Never start over.** Pause, lose your connection, crash or restart, and the download carries on from where it stopped.
- 🌐 **Works with your browser.** A Chrome and Edge extension hands downloads straight to the app.
- 🎬 **Saves video streams.** HLS and DASH streams are downloaded and joined into a single file.
- 🛡️ **Checks what it downloads.** Optional virus scan of every finished file.
- 🌙 **Looks the part.** Light and dark themes, in English, Spanish and French.

<br>

## 🧰 Features

<table>
<tr>
<td width="50%" valign="top">

### ⚡ Downloading

- **Parallel connections** with smart splitting: a connection that finishes early takes over half of the slowest part
- **Resume and recovery**, with progress saved every two seconds
- **Queue and schedule**: hold downloads until you start the queue, or until a set time
- **Speed limit** shared across every download
- **When the queue finishes**: do nothing, close, sleep or shut down, always after a 30-second warning you can cancel
- **Change address**: paste a fresh link when one expires and keep your progress

</td>
<td width="50%" valign="top">

### 🗂️ Organising

- **Categories**: Compressed, Documents, Music, Programs and Video, each with its own folder
- **Search and sort** the list by name, size, progress, speed or status
- **Drag and drop** links in, and finished files out
- **Duplicate detection**: an address already in your list is never added twice without asking
- **Details view** showing every part of a file and each live connection
- **Runs in the background** from the notification area, and can start with Windows

</td>
</tr>
<tr>
<td width="50%" valign="top">

### 🌐 Browser and web

- **Download capture** for Chrome and Edge, with the cookies and referrer the site expects
- **Download button on videos** as you hover over them
- **Download all links** on a page, or just the ones you select
- **Add a list** of addresses at once, with ranges like `part[01-12].zip`
- **Scan a page** for files, up to two levels deep, with saved scan settings
- **Save an offline copy** of a site, with links rewritten so it browses without a connection

</td>
<td width="50%" valign="top">

### 🎬 Video and media

- **HLS** (`.m3u8`) and **DASH** (`.mpd`) streams joined into one file
- **Quality picker**: see the sizes a stream really offers and choose one
- **Separate picture and sound** merged automatically with ffmpeg
- **Convert** finished files to MP4, MP3 or M4A, keeping the original

### 🛡️ Safety and access

- **Virus check** with Windows Defender or a scanner you choose
- **Site logins** stored encrypted for your Windows account
- **Proxy support**: Windows settings, direct, HTTP or SOCKS5

</td>
</tr>
</table>

<br>

## 🚀 Quick start

### 📦 Install

Run **`AWXDownloader-Setup-1.1.0.exe`**. It installs for your account only (no administrator password), includes everything the app needs, and adds a Start menu entry.

> [!NOTE]
> The installer is not code-signed yet, so Windows shows an "unknown publisher" warning when you run it.

### 🛠️ Build from source

**You need:** Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/aw-niranjan/AWX-Downloader.git
cd AWX-Downloader\AWXDownloader

.\build.ps1                      # runs the tests, then publishes to dist\app
.\dist\app\AWXDownloader.exe
```

<details>
<summary><b>Build the installer yourself</b></summary>

<br>

```powershell
winget install JRSoftware.InnoSetup    # once
.\build-installer.ps1                  # makes dist\AWXDownloader-Setup-<version>.exe
```

The installer contains a self-contained build (about 170 MB unpacked), so the PC it goes on needs nothing else. Running it again over an existing install upgrades it, closing the installed copy first if it is running. Uninstall from Windows Settings › Apps; your download list and settings in `%LOCALAPPDATA%\AWX Downloader` are kept.

For unattended installs:

```powershell
AWXDownloader-Setup-<version>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
```

The script behind it is [`installer/AWXDownloader.iss`](installer/AWXDownloader.iss).

</details>

<br>

## 🌐 Browser extension

Works with **Chrome** and **Edge** (version 109 or later).

1. In the app, open **Settings › Behaviour › Browser extension** and choose **Connect**.
2. In the browser, open `chrome://extensions` or `edge://extensions` and turn on **Developer mode**.
3. Choose **Load unpacked** and pick the extension folder shown on that screen.
4. Restart the browser.

Click the rocket icon in the toolbar: **Connected** means you are ready.

> [!TIP]
> After updating the app, press the reload arrow for the extension on the extensions page, then reload any pages that were already open.

<br>

## 🎬 Video streams and ffmpeg

Ordinary downloads and single-track HLS streams work out of the box. For everything else media-related, AWX Downloader uses **ffmpeg**, which is not included:

```powershell
winget install Gyan.FFmpeg
```

| With ffmpeg you also get | |
|---|---|
| 🎞️ DASH streams | Picture and sound downloaded separately, then merged |
| 🔊 HLS with a separate audio track | Sound included in the saved file |
| 📼 Streams saved as MP4 | Instead of the raw `.ts` format |
| 🔁 Convert | MP4, MP3 or M4A from any finished download |

You can also place `ffmpeg.exe` beside `AWXDownloader.exe`, or set its location under **Settings › Downloads**, which shows whether it was found.

<br>

## ⌨️ Command line

| Command | What it does |
|---|---|
| `AWXDownloader.exe <address>` | Adds a download |
| `AWXDownloader.exe --tray` | Starts in the notification area without a window |
| `AWXDownloader.exe --exit` | Asks the running copy to quit. Only a copy running from the same folder obeys, so replacing one copy never closes another |
| `AWXDownloader.exe --register-browsers` | Connects Chrome and Edge to this copy, then exits |
| `AWXDownloader.exe --unregister-browsers` | Removes that connection if it points at this copy, then exits |

<br>

## 🏗️ How it works

```mermaid
flowchart LR
    EXT["🌐 Browser extension<br/>Chrome · Edge"]
    HOST["🔌 NativeHost<br/>small helper program"]
    APP["🖥️ AWX Downloader<br/>WPF app"]
    CORE["⚙️ Core engine"]
    NET(("☁️ Internet"))
    FF["🎬 ffmpeg"]
    AV["🛡️ Virus scanner"]

    EXT -- "native messaging" --> HOST
    HOST -- "named pipe<br/>current user only" --> APP
    APP --> CORE
    CORE --> NET
    CORE -. "optional" .-> FF
    CORE -. "optional" .-> AV
```

### 📁 Project layout

| Folder | What lives there |
|---|---|
| [`src/AWXDownloader.Core`](src/AWXDownloader.Core) | The engine: segmented downloader, HLS and DASH streams, ffmpeg wrapper, queue and scheduler, speed limiter, categories, page scanner, site copier, virus scan, proxy and logins |
| [`src/AWXDownloader.App`](src/AWXDownloader.App) | The WPF app: windows, dialogs, tray icon, themes and translations |
| [`src/AWXDownloader.NativeHost`](src/AWXDownloader.NativeHost) | The helper the browser starts; relays messages to the app |
| [`extension`](extension) | Manifest V3 extension for Chrome and Edge |
| [`installer`](installer) | Inno Setup script |
| [`tests/AWXDownloader.Tests`](tests/AWXDownloader.Tests) | 108 automated tests |
| [`tools`](tools) | Icon drawing and translation-template scripts |

Downloads and settings are stored in `%LOCALAPPDATA%\AWX Downloader`. Files are saved under `Downloads\AWX Downloader` unless you choose another folder.

<br>

## 🧪 Tests

```powershell
dotnet test
```

**108 tests** run the engine against a local test web server that throttles, drops connections and swaps files mid-download. They also check that every translation is complete.

Five of them need ffmpeg and are reported as *skipped* without it. If ffmpeg is not on your PATH, point the tests at it:

```powershell
$env:AWX_TEST_FFMPEG = "C:\path\to\ffmpeg.exe"
```

<br>

## 🌍 Languages

English, Spanish and French are included. A language is a single JSON file, so adding one needs no rebuild.

1. Copy [`src/AWXDownloader.App/Languages/en.json`](src/AWXDownloader.App/Languages/en.json) to a new file named with the language code, for example `de.json`.
2. Set `"name"` to the language's own name and translate each right-hand phrase. Keep `{0}`, `{1}` and `{file}` exactly as they are.
3. Rebuild, or drop the file into the `Languages` folder beside an installed copy. It appears under **Settings › Behaviour › Language**.

`dotnet test` reports any phrase a language file is missing. After changing wording in the app, run `node tools/extract-strings.mjs` to refresh the English template.

> [!NOTE]
> The Spanish and French translations are machine-made and have not been reviewed by native speakers. Corrections are welcome.

<br>

## ⚠️ Good to know

<details>
<summary><b>🎬 Video and streams</b></summary>

<br>

- **Copy-protected (DRM) streams are refused**, by design. Only unencrypted HLS and the standard AES-128 scheme are handled.
- **YouTube videos are not downloaded**, by design. YouTube's terms do not allow it, its delivery is protected, and browser stores reject extensions that do it. The extension says so on YouTube pages.
- **Live streams** are not supported, only finished recordings.
- **Multi-section DASH streams** download only their first section.
- **The download button on videos** follows the player into full screen on sites that put their whole player in full screen. Where a site puts only the bare video in full screen, use the extension's panel instead.

</details>

<details>
<summary><b>🌐 Browser and web</b></summary>

<br>

- **Chrome and Edge only.** There is no Firefox extension.
- **The extension is loaded by hand.** It is not published in a browser store, so the installer cannot add it for you.
- **Capture works through the extension only.** Downloads started by other programs are not intercepted.
- **Downloads behind a form submission (HTTP POST)** cannot be handed over from the browser.
- **Site logins use HTTP Basic authentication.** Sites that sign you in through a web form work through the extension passing your cookies.
- **The offline site copy** saves what a page's HTML and stylesheets name. Content a site loads by script after the page opens is not captured.

</details>

<details>
<summary><b>🖥️ App and installer</b></summary>

<br>

- **A change of language** takes effect the next time the app starts. Error details that come from a server, such as "404 Not Found", stay in English.
- **Tick boxes and focused text boxes** take their highlight from your Windows accent colour, not the app's teal.
- **The installer** has been tested by silent install, upgrade over a running copy and uninstall. Its on-screen pages and its "Connect Chrome and Edge" option have not been clicked through by a person yet.
- **`AWX_DATA_DIR`**: set this environment variable to a folder to run a second, fully separate copy with its own list and settings. Meant for testing.

</details>

<br>

## 🔒 Security

- ✅ Only `http` and `https` addresses are accepted.
- ✅ File names from websites and the browser are stripped of folder parts, so nothing can be written outside the folder you chose.
- ✅ The connection between the browser helper and the app is restricted to the current Windows user, and the helper passes on only "check", "show" and "add" requests.
- ✅ Saved passwords are encrypted with Windows data protection for the signed-in user. A login is sent only to its own site and subdomains.
- ✅ The app reports virus-scan results but never deletes a file itself.
- 🔑 `extension-signing-key.pem` is the private key that fixes the extension's ID. It is git-ignored; keep it private.

<br>

---

<div align="center">

Built with C#, .NET 10 and WPF

**© Analytica Works**

</div>
