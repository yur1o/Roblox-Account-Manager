[![Release](https://img.shields.io/github/v/release/yur1o/Roblox-Account-Manager)](https://github.com/yur1o/Roblox-Account-Manager/releases/latest)
![License](https://img.shields.io/github/license/yur1o/Roblox-Account-Manager)

# Roblox Account Manager (Modern)

A modernized version of [ic3w0lf22/Roblox-Account-Manager](https://github.com/ic3w0lf22/Roblox-Account-Manager): keep many Roblox accounts in one app and launch any of them into a game without logging in and out.

This version keeps the original app's features and data files, and adds a new interface, a safer login window, and tools for running several accounts at once.

## What's new in this version

**New interface**
- Borderless HTML window (WebView2) with Accounts, Servers & Games, Activity, Backups and Settings pages
- Dark and light themes, accent colours, collapsible sidebar, compact account table
- Every classic setting and dialog is in the new UI; the classic window is still there as a fallback
- Password unlock screen in the same style when your data is password-encrypted

**Login and security**
- Add accounts through a WebView2 login window with a throwaway profile per login, replacing the bundled Chromium (PuppeteerSharp)
- Cookies are redacted from logs and never shown in the UI
- Encrypted account backups, session checks, and a local activity history (never stores cookies, tickets or passwords)
- Discord webhook URL is kept in `RAMSettings.ini` and only its last 4 characters are shown

**Launching**
- Launch waves: start a set of accounts in batches with a delay between them
- Launch profiles: save a place, a set of accounts and options, then launch them in one click
- Account priority and custom fields

**Running clients**
- Each running Roblox client is matched to its account, with CPU and RAM use
- Hide, show, minimize or restore client windows
- Live page: a wall of live client views. Click one to play it inside the app window; the others stay hidden behind it
- Optional crash relaunch and auto-rejoin after a lost connection, with limits per hour (off by default, needs Multi Roblox)

**Servers**
- Server list with a score from players, ping and FPS, "Best first" sort and "Join best server"
- Per-place server blacklist and join history

**Discord alerts (optional)**
- Session expired, client crashed, recovery gave up, launch run finished, backups, daily summary

**Fixes**
- Joining works with Roblox's current authentication-ticket request
- Multi Roblox holds Roblox's single-instance lock correctly and waits if Roblox is already open
- Launches no longer hang waiting for the game to close
- Client detection works with Roblox's current `roblox-player:` launch format

## Requirements

- Windows 10 or 11
- [.NET Framework 4.7.2](https://dotnet.microsoft.com/download/dotnet-framework) or newer
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (already installed on most Windows 10/11 PCs). Without it the app opens the classic window.

## Install

1. Download the latest `Roblox.Account.Manager.x.x.x.zip` from [Releases](https://github.com/yur1o/Roblox-Account-Manager/releases/latest).
2. **Extract it** into its own folder (don't run it from inside the zip).
3. Run `Roblox Account Manager.exe`.

**Build it yourself (optional):** with Visual Studio 2022 or the Build Tools (.NET desktop workload), run `msbuild "RBX Alt Manager.sln" /t:Build /p:Configuration=Release`, then copy `Roblox Account Manager.exe`, its `.exe.config`, `libsodium.dll`, `libsodium-64.dll`, `sodium.dll.config`, `log4.config` and the `runtimes` folder from `build\Release`.

**Upgrading from the original 3.x:** close the app, back up your whole folder, then extract the release zip over it (it holds only program files). Your `AccountData.json`, settings and themes are kept as they are.

## Multi Roblox

Multi Roblox lets several Roblox clients run at once. It is off by default: turn it on in **Settings**. The sidebar shows its state:

- **Active**: working
- **Waiting**: Roblox was already open; close every Roblox window, and quit Roblox from the system tray, and it switches to Active

Keep the app open (or minimized) while several clients run: when it closes, Roblox goes back to one client and closes the others.

Crash relaunch and auto-rejoin only work while Multi Roblox is active.

## Warnings

- **Never share your `AccountData.json`** or generate an `rbx-player` link for someone else. Either lets them use your accounts.
- Using alt accounts may be against the rules of some games. Check before you use them there.
- Roblox rate-limits launches. Launching many accounts at once can fail; use launch waves with a delay.

## Developer API and Account Control

The local web API and Account Control work as in the original. See the [original documentation](https://ic3w0lf22.gitbook.io/roblox-account-manager/) and the [Account Control docs](RBX%20Alt%20Manager/Nexus/NexusDocs.md). Change the web server port if you enable any dangerous functions.

## FAQ

**Why is it detected as a virus?**
Some antivirus tools flag it because of features like the Account Control websocket server, which malware also uses. The full source is here, and you can build it yourself.

**Why do some accounts have yellow or red dots?**
The account hasn't been used in over 20 days. Launching it clears the dot. You can hide the dots in Settings.

**Can I join VIP servers?**
Yes. Paste the full VIP server link into the Job ID box and press Join server.

**Does it work on Mac?**
No, Windows only.

## Credits and license

Based on [Roblox Account Manager](https://github.com/ic3w0lf22/Roblox-Account-Manager) by ic3w0lf22 and its contributors. This version is modified from the original.

Licensed under the [GNU GPL v3](LICENSE), the same as the original.
