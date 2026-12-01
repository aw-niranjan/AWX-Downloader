# AWX Downloader

A download manager for Windows by Analytica Works, written in C# on .NET 10 (WPF).

## What it does

- **Fast, resumable downloads.** A file is split into parts fetched over several connections at once. A connection that finishes early takes over half of the slowest part. Progress is saved every two seconds, so a download continues after a pause, a dropped connection, a crash or a restart.
- **Queue, schedule and speed limit.** "Add to queue" holds a download until you start the queue or the schedule does. You set how many downloads run at once and one speed cap shared by all of them. When the queue finishes the app can do nothing, close, put the PC to sleep or shut it down, always after a 30-second warning you can cancel.
- **Categories.** Downloads are labelled by type (Compressed, Documents, Music, Programs, Video) and, unless you pick a folder yourself, saved into a subfolder of that name. The sidebar filters the list by category or by finished and unfinished.
- **Add a list.** Paste many addresses at once. A range in square brackets, such as `part[01-12].zip` or `[a-f]`, expands into one download per value.
- **Scan a page.** Lists the files a web page links to, optionally following links one or two levels deep, so you can pick which to download. It honours `robots.txt` for the pages it follows. The choices for a scan you repeat can be saved under a name.
- **Save an offline copy of a site.** Copies a site's pages, with their pictures, styles and scripts, into a folder and rewrites the links so the copy can be browsed without a connection. It stays on the starting site, honours `robots.txt` and pauses between pages.
- **Virus check.** Optionally checks each finished download with Windows Defender, or with another scanner you name. A reported threat is shown in red on the download and in a notification; the file is never deleted by the app.
- **Dark mode and languages.** Light, dark, or the same as Windows. English, Spanish and French are included; a language is one JSON file, so more can be added without rebuilding.
- **Change address.** When a download link expires, paste a fresh one and the download carries on from where it stopped.
- **Runs in the background.** Closing the window keeps the app in the notification area; downloads and the schedule continue. It can start with Windows.
- **Browser capture.** A Chrome/Edge extension hands downloads to the app (with the cookies and referrer the site expects) and adds "Download with AWX Downloader" to the right-click menu.
- **Download button on videos.** Hovering over a video on a page shows a "Download video" button. It can be switched off in the extension's panel.
- **Download all links.** Right-click a page for "Download all links on this page", or select some text first for "Download selected links". The links open in the app for review before anything is added.
- **Find and arrange.** Search the list by name or address, click a column heading to sort, drag links onto the window to add them, and drag finished downloads out to a folder. An address already in the list is not added twice without asking.
- **Clipboard.** Optionally offers to download when you copy a file's address.
- **Video streams.** The extension lists the video and audio a page loads. HLS (`.m3u8`) and DASH (`.mpd`) streams are downloaded part by part and joined into one file. When picture and sound come as separate tracks, ffmpeg merges them. You choose the quality: a usual choice in Settings, and per download you can see the sizes a stream really offers and pick one.
- **Convert.** Right-click a finished download and choose Convert to make an MP4, or an MP3 or M4A of the sound. The original is kept. Needs ffmpeg.
- **Details.** Double-click an unfinished download to see each part of the file, how far it has got, and which connections are active.
- **Site logins and proxy.** Save a user name and password for sites that ask for one (stored encrypted for your Windows account). Use the Windows proxy, no proxy, or your own HTTP or SOCKS5 proxy.

## Requirements

- Windows 10 or 11
- .NET 10 SDK to build; the .NET 10 Desktop Runtime to run
- Chrome or Edge 109+ for the extension (optional)
- ffmpeg for DASH streams, streams with separate sound, saving streams as MP4, and converting (optional)

### ffmpeg

ffmpeg is not included. Install it with `winget install Gyan.FFmpeg`, or put `ffmpeg.exe` beside `AWXDownloader.exe`, or set its location under Settings › Downloads. That screen shows whether it was found. Without it, ordinary downloads and single-track HLS streams still work.

## Build and run

```powershell
.\build.ps1                 # runs the tests, then publishes to dist\app
.\dist\app\AWXDownloader.exe
```

`.\build.ps1 -SkipTests` publishes without running the tests. If the app is running from that folder, the script asks it to exit first.

### Installer

```powershell
winget install JRSoftware.InnoSetup    # once
.\build-installer.ps1                  # makes dist\AWXDownloader-Setup-<version>.exe
```

The installer contains a self-contained build (about 170 MB unpacked), so the PC it is installed on needs nothing else. It installs for the current user without an administrator password, adds a Start menu entry and an uninstaller, and can connect Chrome and Edge, add a desktop shortcut and start the app at sign-in. It is not code-signed: Windows will warn people who run it until you sign it with a certificate. The installer script is `installer\AWXDownloader.iss`.

Running the installer again over an existing install upgrades it; it closes the installed copy first if it is running. Uninstall from Windows Settings › Apps. The user's download list and settings in `%LOCALAPPDATA%\AWX Downloader` are kept on uninstall.

For unattended installs: `AWXDownloader-Setup-<version>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART`.

### Command line

| Command | Effect |
|---|---|
| `AWXDownloader.exe <address>` | Adds a download (opens the add dialog unless that is turned off in Settings) |
| `AWXDownloader.exe --tray` | Starts in the notification area without a window |
| `AWXDownloader.exe --exit` | Asks the running copy to quit. Only a copy running from the same folder obeys, so replacing one copy never closes another |
| `AWXDownloader.exe --register-browsers` | Connects Chrome and Edge to this copy, then exits (used by the installer) |
| `AWXDownloader.exe --unregister-browsers` | Removes that connection if it points at this copy, then exits |

Setting the `AWX_DATA_DIR` environment variable to a folder makes the app keep its list and settings there and run as a separate copy alongside the normal one. This is meant for testing.

## Browser integration (optional)

In the app, open **Settings › Behaviour › Browser extension**. That screen connects Chrome and Edge to the app (one small file beside the app and one registry value per browser, for your Windows account only) and shows the folder to load the extension from:

1. Open `chrome://extensions` or `edge://extensions` and turn on **Developer mode**.
2. Choose **Load unpacked** and pick the extension folder shown on that screen.
3. Restart the browser if it was open.

After updating the app, press the reload arrow for the extension on that browser page, and reload any web pages that were already open.

`.\install-browser-integration.ps1` does the connecting step from a script, and `-Uninstall` undoes it. If the app's folder moves, connect again, because the connection stores the helper's full path.

## How the pieces fit

```
Browser extension ──native messaging (stdio)──▶ AWXDownloader.NativeHost.exe
                                                        │ named pipe (current user only)
                                                        ▼
                                                 AWXDownloader.exe  (WPF)
                                                        │
                                                 AWXDownloader.Core (engine)
```

| Folder | Contents |
|---|---|
| `src/AWXDownloader.Core` | Engine: segmented downloader, HLS and DASH stream downloader, ffmpeg wrapper, queue and scheduler, speed limiter, categories, list expansion, page scanner, proxy and logins, persistence, pipe protocol |
| `src/AWXDownloader.App` | The WPF window, dialogs, tray icon and settings |
| `src/AWXDownloader.NativeHost` | Small console program the browser starts; relays messages to the app and starts the app if needed |
| `extension` | Manifest V3 extension for Chrome and Edge |
| `installer` | Inno Setup script for the installer |
| `src/AWXDownloader.App/Languages` | One JSON file per language; `en.json` is the template |
| `tools/extract-strings.mjs` | Rebuilds `en.json` from the app's text; run it after changing any wording |
| `tests/AWXDownloader.Tests` | 108 tests that run the engine against a local test web server, and check that every translation is complete. Five need ffmpeg and are reported as skipped without it; set `AWX_TEST_FFMPEG` to its path if it is not on the PATH |
| `tools/make-icons.ps1` | Draws the app and extension icons |

Downloads and settings are stored in `%LOCALAPPDATA%\AWX Downloader`. Files are saved under `Downloads\AWX Downloader` unless you choose another folder.

## Limitations

- **Copy-protected (DRM) streams are refused**, by design. Only unencrypted HLS and the standard AES-128 scheme are handled.
- **Live streams** are not supported, only finished recordings.
- **YouTube videos are not downloaded**, by design. YouTube's terms do not allow it, its delivery is protected, and browser stores reject extensions that do it. The extension says so on YouTube pages instead of offering a download.
- **DASH streams** with separate picture and sound, which is nearly all of them, need ffmpeg. Only the first section (period) of a multi-section stream is downloaded.
- **HLS with a separate audio track** needs ffmpeg to include the sound; without it the picture alone is saved and the item says so.
- **Downloads behind a form submission (HTTP POST)** cannot be handed over from the browser; the app repeats the request as a plain GET.
- **Capture works through the browser extension only.** There is no system-wide network driver, so other programs' downloads are not intercepted.
- **Chrome and Edge only**; there is no Firefox extension yet.
- **Site logins use HTTP Basic authentication only.** Sites that sign you in through a web form are handled by the browser extension passing your cookies, not by a saved login.
- The extension is loaded unpacked; it is not published in a browser store, so the installer cannot add it to the browser for you.
- The download button on videos follows the player into full screen on sites that put their whole player in full screen. Where a site puts only the bare video in full screen, the button cannot be shown; use the extension's panel there.
- **Translations are machine-made** and have not been reviewed by native speakers. Error details that come from a server (such as "404 Not Found") stay in English. A change of language takes effect when the app next starts.
- **The standard controls** (tick boxes, focused text boxes) take their highlight from the Windows accent colour, not the app's teal.
- **The offline site copy** saves what a page's HTML and stylesheets name. Content that a site loads with scripts after the page opens is not captured.

## Adding a language

1. Copy `src/AWXDownloader.App/Languages/en.json` to a new file named with the language code, for example `de.json`.
2. Set `"name"` to the language's own name, and replace each right-hand phrase with its translation. Keep `{0}`, `{1}` and `{file}` exactly as they are.
3. Rebuild, or simply drop the file into the `Languages` folder beside an installed copy. It appears under Settings › Behaviour › Language.

`dotnet test` reports any phrase a language file is missing.
- The installer has been tested by silent install, upgrade over a running copy and uninstall. Its on-screen wizard pages and its "Connect Chrome and Edge" option have not been clicked through by a person yet.

## Security notes

- The app only accepts `http` and `https` addresses.
- File names from websites and from the browser are stripped of folder parts, so a download cannot be written outside the chosen folder.
- The pipe between the helper and the app is restricted to the current Windows user, and the helper passes on only "check", "show" and "add" requests from the browser.
- Saved passwords (site logins and the proxy) are encrypted with Windows data protection for the signed-in user; `settings.json` never holds them as text. A login is sent only to its own site and subdomains.
- `extension-signing-key.pem` is the private key that fixes the extension's ID. It is git-ignored; keep it private.
