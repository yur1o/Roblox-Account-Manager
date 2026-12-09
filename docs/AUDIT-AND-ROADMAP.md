# Roblox Account Manager (yur1o fork) — Audit & Roadmap

_Audit date: 2026-12-07. Baseline: upstream ic3w0lf22 3.7.2 (`c2b13d14`) plus this fork's uncommitted work._
_Method: code read by the orchestrator (Opus), external research by the researcher (Haiku), sources at the end. "UNVERIFIED" = could not be confirmed from a primary source._

## 0. Already done in this fork

| Change | Status |
|---|---|
| Local web API: password bypass, inverted cookie check, browser (Origin / Sec-Fetch) requests blocked, constant-time password compare | Done, tested against a running build |
| Build fixed (CefSharp version mismatch, repo-local `nuget.config`) | Done |
| RestSharp 112.1.0, System.Text.Json 8.0.5, log4net 3.3.0 (advisories fixed) | Done, smoke-tested |
| CefSharp fallback removed (Win7-only; critical CVE; unverified runtime download) | Done, smoke-tested |
| Config self-check compares bytes instead of a stale hard-coded hash | Done |
| Stage 5: modern HTML UI in WebView2 (`Forms/ModernShell.cs`, `Classes/ModernBridge.cs`, `UI/`): Accounts, Settings, Backups, Activity, Add account; dark/light + 4 accents; embedded files served from an allowlist on `https://ram.local/`, CSP, navigation locked, origin-checked command allowlist, no cookies/passwords ever sent to the page; classic window kept (`[General] ModernUI`, automatic fallback when the WebView2 runtime is missing). Server list and Account Utilities still open the classic windows. Ship the `runtimes\` folder (WebView2Loader.dll) next to the exe | Done, tested with fake accounts; not verified live: real launch, browser login, follow, drag-and-drop, import Cancel, 150% DPI |
| Stage 4: password-encrypted backup/restore (`.rambak`, existing Argon2+SecretBox crypto, merge never deletes, one replace/skip/cancel prompt), local activity history (`ActivityLog.txt`, redacted, 1 MB cap, viewer, can be turned off), session-expired notice (once per account per run) + startup summary, opt-in 6-hourly session check | Done, tested with fake accounts; not verified live: added/imported log lines from a real login, 429 stop |
| Stage 3: Dark/Light theme presets (fresh installs were already dark), search/filter (Ctrl+F, Esc), favorites ★ + "★ only", tags, session status column (Valid/Expired/Unknown, 401 only) + Check Sessions (F5), keyboard shortcuts, empty-list messages, tooltips | Done, tested with fake accounts + local fake server; not verified live: a real "Valid" result. Known: dark-theme group headers stay low-contrast, context menus unthemed |
| Stage 2: async import (progress, cancel, 429 retry), launches off the UI thread with per-account duplicate guard, list mutations marshalled to the UI thread + snapshot-based saves, presence single-flight + 429 back-off, success pop-ups → status line, readable network errors | Done, tested against a slow fake server + save/edit race stress test; not verified live: real launch, real Roblox 429, "Replace session?" prompt |
| Stage 1: atomic saves + save bugs (B1–B3), DPAPI CurrentUser, bypass features removed (S1), no new stored passwords + "Clear Saved Passwords", AutoCookieRefresh opt-in, VC++ prompt, rotated-cookie capture + clear validation errors (B4, B5), central log redaction + clipboard auto-clear, import/replace safeguards, Account Control opt-in | Done, tested with fake accounts; not verified live: real login/2FA, cookie rotation against Roblox, "Replace session?" prompt, VC++ prompt |
| Stage 0: updater → this fork (`Program.RepoSlug`), Nexus.lua served by the local Account Control server, watcher patterns built-in only | Done, smoke-tested (updater untested until the fork has a release) |

## 1. Architecture

- C# WinForms, .NET Framework 4.7.2, old-style `.csproj` + `packages.config`, Costura.Fody (embeds DLLs into the exe).
- One very large main form: `AccountManager.cs` (~93 KB) holds startup, persistence, the local web API, launching, menus and timers.
- `Classes/Account.cs` — one account = `.ROBLOSECURITY` cookie + username/id + Group/Alias/Description/Fields; all Roblox web calls go through `MakeRequest` (RestSharp, cookie attached).
- `Classes/AccountBrowser.cs` — login via PuppeteerSharp 10 (downloads its own Chromium) + PuppeteerExtraSharp stealth.
- `Nexus/*` — "Account Control": local WebSocket server (port 5242) that a Lua script running inside Roblox (via a script executor) connects to.
- Storage: `AccountData.json` next to the exe, `RAMSettings.ini`, `RAMTheme.ini`, `log.txt` (log4net).

Code health indicators: 21 empty `catch {}`, 24 synchronous RestSharp `Execute` calls (several on the UI thread), 23 `async void` methods.

## 2. Existing features

Add account (browser login, cookie import, drag-and-drop cookie, bulk user:pass), remove, groups (drag between groups), alias/description/custom fields, join game / follow user / VIP server join, server list & favorites, recent games, multi-Roblox (off by default), account utils (change password/email, block list, display name, avatar copy, PIN unlock, sign out other sessions), presence indicators and "aging" dots, local web API, Account Control (Nexus), theme editor, password-encrypted storage option, auto-updater.

## 3. Broken or unreliable

| # | Problem | Where | Effect |
|---|---|---|---|
| B1 | Deleting the **last** account is never saved (`SaveAccounts` returns when the list is empty unless bypassed) | `AccountManager.cs:358`, `Remove_Click` | Account reappears after restart |
| B2 | Save rate-limit uses `.Seconds` (0–59 component) instead of `TotalSeconds` | `AccountManager.cs:358` | ~1 in 30 saves silently skipped for the whole session |
| B3 | Save writes the file in place (`File.WriteAllBytes`) | `AccountManager.cs:362-379` | Crash/power loss mid-write corrupts `AccountData.json` (README FAQ "gets corrupted often") |
| B4 | Cookie rotation ignored: `Set-Cookie` replacements are never stored | `Account.cs:110` | Roblox's new cookie format (on/after 1 May 2026) will silently log accounts out |
| B5 | Validation cannot tell "invalid cookie" from "network down" | `Account.cs:91-108` | Import fails with a generic error; offline start can mark accounts bad |
| B6 | `signoutfromallsessionsandreauthenticate` likely stale (docs list `/v2/logoutfromallsessionsandreauthenticate`) | `Account.cs:367` | "Sign out other sessions" and auto-refresh may fail — UNVERIFIED |
| B7 | Account validation, CSRF and auth-ticket calls are synchronous | `Account.cs:95,120,138` | UI freezes during bulk import and launches |
| B8 | Many undocumented Roblox endpoints (auth ticket, PIN, gamejoin, PlaceLauncher) | `Account.cs` | May break without notice; Roblox cut cookie-API rate limits in May 2026 |

## 4. Missing functionality

Search/filter box, favorites/pinning, tags beyond one group, clear valid/expired/unknown status, session-expiry notifications, encrypted export/backup with restore, activity history, keyboard shortcuts, confirmation before an import replaces an existing account's session, loading/empty states.

## 5. UI/UX problems

- Dense single window with many unlabeled or rarely used buttons; advanced actions buried in context menus.
- Light theme by default; dark only via a manual theme editor (`RAMTheme.ini`) with inconsistent coverage.
- Blocking `MessageBox` for almost every result, including success.
- No search; group management via drag-and-drop only.
- Errors such as "Invalid Account" give no next step.

## 6. Security concerns (ranked)

| # | Concern | Where | Severity |
|---|---|---|---|
| S1 | **CAPTCHA solving via third-party service** (`api.nopecha.com`), stealth plugin to evade bot detection, automated credential typing for bulk login, proxy rotation, signup capture | `AccountBrowser.cs:81-310` | Critical (policy + account-ban risk; sends captcha data and an API key to a third party) |
| S2 | Default storage uses DPAPI **LocalMachine** + a public hard-coded "entropy": any user/process on the PC can decrypt | `AccountManager.cs:92,378` | High |
| S3 | Roblox **passwords stored** with accounts (`SavePasswords` default true) and captured from the login form | `AccountManager.cs:573`, `AccountBrowser.cs:301` | High |
| S4 | **AutoCookieRefresh on by default**: for accounts unused 20+ days the app silently signs them out of all other devices | `AccountManager.cs:795-815` | High (unexpected, session-replacing) |
| S5 | Startup silently downloads and runs the VC++ installer without asking | `AccountManager.cs:205-219` | Medium |
| S6 | Auth tickets / launch URIs copied to the clipboard and never cleared | `AccountManager.cs` (copy menu items) | Medium |
| S7 | Logs include raw Roblox response bodies and full exceptions | `Account.cs:425`, `MissingAssetControl.cs:112`, `ServerList.cs:604`, `AccountBrowser.cs:195` | Medium (no redaction) |
| S8 | `ImportCookie` web-API method needs no password | `AccountManager.cs` (`SendResponse`) | Medium (only with web server on) |
| S9 | Importing a cookie for an existing user silently replaces its session | `AccountManager.cs:575-586` | Medium |
| S10 | libsodium-net 0.10.0 unmaintained since 2017 (password-mode crypto) | `Classes/Cryptography.cs` | Low–Medium (algorithms are fine: Argon2 + XSalsa20-Poly1305) |
| S11 | Account Control script runs inside the Roblox client through a third-party executor; Roblox acts against modified clients | `Nexus/Nexus.lua` | Policy risk — needs owner decision |
| S12 | Multi-Roblox holds Roblox's singleton mutex to defeat its single-instance guard; Roblox: "does not officially support" multiple clients | `AccountManager.cs:1200-1219` | Policy risk — already off by default |

## 7. Performance bottlenecks

Synchronous network calls on the UI thread (B7); one request per account during bulk import; `HttpClient` created per call in several places; presence polling every 2 minutes is within Roblox's new 100 req/min cookie limit for normal account counts but should back off on 429; PuppeteerSharp downloads a ~150 MB Chromium on first run.

## 8. Roadmap (decided by the orchestrator)

Order = risk removed per unit of effort. Each stage: Sonnet builds → Sonnet tests → Opus reviews → revise → approve.

**Stage 1 — Data safety & security (S–M)**
1. Atomic saves (write temp file, then `File.Replace` with backup); fix B1 and B2.
2. Default storage → DPAPI CurrentUser with a format version; reads old LocalMachine files and re-saves (no data loss, nothing deleted).
3. Remove CAPTCHA solving, stealth plugin, proxy rotation, automated credential typing and password capture (S1). Login stays interactive: the user types and solves everything themselves.
4. Stop storing passwords for new accounts; existing stored passwords are kept until the user removes them from a new "Clear saved passwords" action (never auto-deleted).
5. AutoCookieRefresh off by default, explicit opt-in with explanation (S4). VC++ install asks first (S5).
6. Persist rotated cookies from `Set-Cookie`; treat 401 as "needs re-login", network errors as "unknown" (B4, B5).
7. Log redaction for cookies, tickets, CSRF tokens, passwords; clear copied tickets from the clipboard after 30 s (S6, S7).
8. `ImportCookie` requires the web API password; confirm before an import replaces an existing session (S8, S9).

**Stage 2 — Reliability & responsiveness (M)**
Async validation/import with progress and cancel; no network calls on the UI thread for import/launch; 429 back-off for presence; fewer blocking success dialogs (status bar messages instead).

**Stage 3 — UI modernization in place (M)**
Stay on .NET Framework WinForms (no rewrite). Dark theme as default with a consistent palette, light theme option; search/filter box; favorites; tags; clear status column (valid / expired / unknown); keyboard shortcuts; loading/empty states; reorganized toolbar.

**Stage 4 — Account management extras (M)**
Encrypted export/backup + restore with warnings; local activity history (no secrets); session-expiry notification.

**Later, separate projects (L)**: .NET 10 migration (.NET 8/9 are out of support), WebView2 login replacing PuppeteerSharp (drops the Chromium download), Sodium.Core migration with test vectors, sidebar navigation shell.

**Not planned**: plugin system (arbitrary code execution risk), anything that automates login, CAPTCHA or account creation.

## 9. Owner decisions needed

1. **Account Control (Nexus)** — keep as is, keep but off by default with a warning, or remove? It depends on running a script executor inside Roblox.
2. **Multi-Roblox** — keep off by default with the existing warning, or remove?
3. **Bulk "User:Pass" import** — will be removed in Stage 1 (it only works by automating credential entry). Cookie import stays.

## Sources

- Roblox cookie format change: https://devforum.roblox.com/t/upcoming-roblosecurity-cookie-format-changes/4328913
- Cookie-API rate limits / human-only use: https://devforum.roblox.com/t/roblox-data-stewardship-principles-cookie-based-api-update/4579220
- Account session protection: https://devforum.roblox.com/t/introducing-account-session-protection/2668306
- Modified clients / multiple clients: https://devforum.roblox.com/t/an-update-on-automated-action-against-modified-clients/3640609
- Auth API reference: https://create.roblox.com/docs/cloud/reference/domains/auth.md
- DPAPI scopes: https://learn.microsoft.com/en-us/dotnet/standard/security/how-to-use-data-protection
- libsodium-net / Sodium.Core: https://www.nuget.org/packages/libsodium-net , https://www.nuget.org/packages/Sodium.Core
- .NET support policy: https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core
- WebView2 WinForms: https://learn.microsoft.com/en-us/microsoft-edge/webview2/get-started/winforms
