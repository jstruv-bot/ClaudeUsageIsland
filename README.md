# Claude Usage Island

A tiny always-on-top overlay for **Windows and macOS** that shows your Claude usage limits, Google Antigravity (`agy`) usage limits, and live System CPU & RAM usage (with sparkline graphs) as a small pill you can place anywhere on screen.

![Claude Usage Island](docs/screenshot.png)

- **Claude row** (orange tint): 5-hour session (`5h`) and 7-day weekly (`7d`, plus per-model weekly limits when reported)
- **Antigravity row** (Gemini green tint, shown automatically when `agy` is installed): Gemini 5-hour (`5h`) and weekly (`7d`) usage converted to `% used` (**Show → Antigravity other providers (Claude / GPT)** stacks an extra green row downward beneath it, reusing the Claude icon, with its own `5h` / `7d` columns)
- **System row** (light pink tint): live **CPU** and **RAM** usage percentages with inline rolling sparkline area graphs (sampled every 2 s via native OS counters; hovering shows CPU avg/peak and RAM GB used/total)
- Bars, graphs, and numbers turn green → amber (50%+) → red (80%+)

## Download

Get the latest version from the [releases page](https://github.com/jstruv-bot/ClaudeUsageIsland/releases/latest).

### Windows

Download `ClaudeUsageIsland.exe` and run it. There's nothing to install, and it's a single ~40 KB file with no dependencies.

The exe isn't code-signed, so Windows SmartScreen may warn you the first time. Click **More info → Run anyway**, or build it yourself (see below).

Requires Windows 10 or 11 (it uses the .NET Framework 4.x that ships with Windows).

### macOS

Download `ClaudeUsageIsland-mac.zip`, unzip it, and move **ClaudeUsageIsland.app** to your Applications folder. It's a universal app for both Apple Silicon and Intel Macs.

The app isn't notarized by Apple, so macOS blocks it the first time you open it. To allow it:
- **macOS 15 or later:** try to open it, then go to **System Settings → Privacy & Security** and click **Open Anyway**.
- **macOS 12–14:** right-click the app, choose **Open**, then click **Open** again.

Alternatively, run `xattr -dr com.apple.quarantine /Applications/ClaudeUsageIsland.app` in Terminal.

Requires macOS 12 or later.

### Both

You need [Claude Code](https://docs.anthropic.com/en/docs/claude-code) installed and signed in with a Claude subscription (and/or Google Antigravity CLI `agy` installed and signed in for the Antigravity row). The app reuses those logins.

## Usage

| Action | What it does |
|---|---|
| Drag the pill | Move it anywhere; the position is remembered |
| Click the pill | Refresh now |
| Right-click the pill (Mac: also Control-click) | Menu |
| Tray icon (Windows) / menu bar icon (Mac) | Menu, plus your session usage at a glance |
| Hover | Show reset times (when *Style → Expand on hover* is on; 5h shows reset clock time, 7d shows time remaining) |

Menu options:
- **Lock position**: stops the pill from being dragged
- **Style**: Island (labels + bars) or Number only, and Expand on hover
- **Show**: toggle **Claude**, **Antigravity (agy)**, and **System (CPU & RAM)** rows independently, **Antigravity other providers (Claude / GPT)** (off by default), choose which row sits on top (**Top row**), choose which limit windows and system metrics (**CPU usage**, **RAM usage**, **CPU & RAM graphs**) appear, **Countdown labels** (replace `7d` with time left until reset, e.g. `2d`, while keeping `5h` compact), and **Hide when limits reached** (hide any quota row whose shown limit reaches 100%, or hide the entire pill if all shown rows are at 100%, then bring them back once reset; the tray/menu bar icon stays visible)
- **Size**: continuous scale slider from `50%` to `200%` (default `100%`, with a Reset button)
- **Opacity**
- **Refresh every**: 15 sec / 30 sec / 1 / 2 / 5 / 10 / 15 minutes (default 5 min)
- **Click-through**: mouse clicks pass through the pill (use the tray or menu bar icon for the menu)
- **Start with Windows** / **Open at Login** (Mac, macOS 13 or later): on by default and stored in settings (`StartWithWindows` / `OpenAtLogin`), so it stays enabled on startup unless you turn it off in the menu or settings.

The tray / menu bar icon shows a ring for your session usage (dual concentric rings when both Claude and Antigravity are shown; on Mac, with the percentage(s) next to it) with a small amber badge dot when showing stale data, and its tooltip lists limits with reset times.

If the numbers can't be updated, the last values stay on screen with the reason in amber, e.g. *Offline* or *Login expired*.

Claude Code's login token lasts about 8 hours and only Claude Code (or a tool using its login, like OpenCode) renews it; this app never does, so it can't log you out of anything. After a reboot or a long break the token may have expired. The pill then shows your last known numbers dimmed (limits that have reset since show 0%) until the login is renewed, and updates the moment it is.

Anthropic rate-limits the usage endpoint per Claude login, shared with Claude Code and any other usage tools you run. If it answers *Rate limited*, the app sends nothing until the time the server asks for (or 5 min, then 10, 20, 40, up to an hour), then retries on its own. The menu shows when. Clicks and *Refresh now* are paused during that wait, because retrying early keeps the limit in place. Claude Code's login token lasts a few hours and is renewed when you use Claude Code, so opening Claude Code fixes *Login expired*.

## How it works

The app reads the access token that Claude Code saves when you sign in:
- **Windows:** `%USERPROFILE%\.claude\.credentials.json` (or `%CLAUDE_CONFIG_DIR%`)
- **macOS:** the `Claude Code-credentials` item in your login Keychain, read with Apple's `security` tool, falling back to `~/.claude/.credentials.json`

It then calls the same usage endpoint Claude Code uses (`https://api.anthropic.com/api/oauth/usage`).

- **Read-only:** it never writes the credentials or refreshes the token, so it can't interfere with your Claude Code login.
- **Talks only to Anthropic:** the token is sent only to `api.anthropic.com`. There's no telemetry and no other network traffic.
- **Unofficial:** that endpoint isn't a public, documented API and could change.

For Antigravity, when `agy` is installed (`%LOCALAPPDATA%\agy\bin\agy.exe` on Windows, `/opt/homebrew/bin/agy`, `/usr/local/bin/agy`, `~/.local/bin/agy`, or `PATH` on macOS), the app polls `agy usage --output-format json` (read-only) and converts `remaining_fraction` to `% used` (`(1 - remaining_fraction) * 100`).

For System metrics, the app samples local OS kernel counters every 2 seconds (`GetSystemTimes` + `GlobalMemoryStatusEx` on Windows; Mach `host_statistics` + `host_statistics64` on macOS) with zero subprocesses or network calls, keeping a rolling 45-sample (~90 s) history for the inline CPU and RAM sparkline graphs.

Settings are stored in `%APPDATA%\ClaudeUsageIsland\settings.ini` on Windows and in the app's preferences on Mac (`defaults read io.github.jstruv-bot.ClaudeUsageIsland`).

## Build from source

**Windows:** no SDK needed. The build uses the C# compiler that comes with Windows:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

This writes `dist\ClaudeUsageIsland.exe`. Close any running copy first, or the build can't overwrite the exe. The whole app is a single file, `src/ClaudeUsageIsland.cs`. It's limited to C# 5 because that's what the built-in compiler supports.

**macOS:** needs the Xcode command line tools (`xcode-select --install`):

```bash
bash mac/build.sh
```

This writes `mac/dist/ClaudeUsageIsland.app` and a zip. The app is a single Swift file, `mac/ClaudeUsageIsland.swift`. GitHub Actions builds it on every change under `mac/` and attaches the zip to each release.

See [HANDOFF.md](HANDOFF.md) for architecture notes.

## Uninstall

**Windows:** right-click the pill and turn off **Start with Windows**, then choose **Exit**. Delete the exe and the `%APPDATA%\ClaudeUsageIsland` folder.

**macOS:** turn off **Open at Login** in the menu, choose **Quit**, and move the app to the Trash. To remove its settings too, run `defaults delete io.github.jstruv-bot.ClaudeUsageIsland`.

## License

[MIT](LICENSE)

---

Not affiliated with or endorsed by Anthropic.
