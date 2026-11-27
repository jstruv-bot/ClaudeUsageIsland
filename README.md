# Claude Usage Island

A tiny always-on-top overlay for Windows that shows your Claude usage limits as a small pill you can place anywhere on screen.

![Claude Usage Island](docs/screenshot.png)

- **5h**: your current 5-hour session limit
- **7d**: your weekly limit (plus per-model weekly limits when your plan reports them)
- Bars and numbers turn green → amber (50%+) → red (80%+)

## Download

Grab `ClaudeUsageIsland.exe` from the [latest release](https://github.com/jstruv-bot/ClaudeUsageIsland/releases/latest) and run it. There's nothing to install, and it's a single ~40 KB file with no dependencies.

The exe isn't code-signed, so Windows SmartScreen may warn you the first time. Click **More info → Run anyway**, or build it yourself (see below).

**Requirements**
- Windows 10 or 11 (uses the .NET Framework 4.x that ships with Windows)
- [Claude Code](https://docs.anthropic.com/en/docs/claude-code) installed and signed in with a Claude subscription. The app reuses that login.

## Usage

| Action | What it does |
|---|---|
| Drag the pill | Move it anywhere; the position is remembered |
| Click the pill | Refresh now |
| Right-click the pill or tray icon | Menu |
| Hover | Show reset times (if *Style → Expand on hover* is on) |

Menu options:
- **Lock position**: stops the pill from being dragged
- **Style**: Island (labels + bars) or Number only, and Expand on hover
- **Show**: choose which limits appear
- **Size**: Small / Medium / Large
- **Opacity**
- **Refresh every**: 1 / 2 / 5 / 10 minutes
- **Click-through**: mouse clicks pass through the pill (use the tray icon for the menu)
- **Start with Windows**

The tray icon shows a ring for your session usage, and its tooltip lists both limits with reset times.

If the numbers can't be updated, the last values stay on screen with the reason in amber, e.g. *Offline* or *Login expired*. Claude Code's login token lasts a few hours and is renewed when you use Claude Code, so opening Claude Code fixes *Login expired*.

## How it works

The app reads the access token from `%USERPROFILE%\.claude\.credentials.json` (or `%CLAUDE_CONFIG_DIR%`), which Claude Code creates when you sign in. It then calls the same usage endpoint Claude Code uses (`https://api.anthropic.com/api/oauth/usage`).

- **Read-only:** it never writes the credentials file or refreshes the token, so it can't interfere with your Claude Code login.
- **Talks only to Anthropic:** the token is sent only to `api.anthropic.com`. There's no telemetry and no other network traffic.
- **Unofficial:** that endpoint isn't a public, documented API and could change.

Settings are stored in `%APPDATA%\ClaudeUsageIsland\settings.ini`.

## Build from source

No SDK needed. The build uses the C# compiler that comes with Windows:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

This writes `dist\ClaudeUsageIsland.exe`. Close any running copy first, or the build can't overwrite the exe. The whole app is a single file, `src/ClaudeUsageIsland.cs`. It's limited to C# 5 because that's what the built-in compiler supports. See [HANDOFF.md](HANDOFF.md) for architecture notes.

## Uninstall

Right-click the pill and turn off **Start with Windows**, then choose **Exit**. Delete the exe and the `%APPDATA%\ClaudeUsageIsland` folder.

## License

[MIT](LICENSE)

---

Not affiliated with or endorsed by Anthropic.
