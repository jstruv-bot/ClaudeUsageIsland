# Handoff: Claude Usage Island

**Goal:** a tiny always-on-top pill (Windows + macOS) showing Claude usage limits (5-hour session, 7-day weekly, per-model weekly) from Claude Code's login. Public repo: https://github.com/jstruv-bot/ClaudeUsageIsland (MIT). User-facing docs: `README.md`; release notes on GitHub Releases.

## Current state
- **Branch:** `quiet-expired` (pushed, CI green), 1 commit ahead of `main`. It hasn't been merged or released; the user says "push" to merge and release. Latest release: v1.3.1. The mac `Info.plist` version is still 1.3.1; bump it to 1.3.2 when releasing.
- **Branch contents:** the last good numbers are cached (Windows `%APPDATA%\ClaudeUsageIsland\last-usage.txt`, Mac UserDefaults `LastUsage`; percentages and reset times only). While the phase is `AuthExpired`, the pill shows them dimmed (alpha 115) with no badge. A window whose reset time has passed shows 0%. It also includes another session's reviewed Mac change: the credentials file watcher no longer listens for `.attrib`, which avoids a read → atime → event loop.
- **Windows build:** `dist\ClaudeUsageIsland.exe` is this build, running on the user's machine with startup on.
- **Mac:** CI only (no Mac here). Verified: compiles with no warnings, smoke launch, 429/Retry-After mock test, expired-login cached render. Never run on a real Mac with a real login.

## Next steps
1. When the user approves: merge `quiet-expired` → `main`, bump the mac version, `gh release create v1.3.2 dist\ClaudeUsageIsland.exe --notes-file <utf8 file>`. CI attaches the mac zip.
2. Untested: multi-monitor, click-through, most menu items by real clicks, and Mac drag/hover/menus/Open at Login on real hardware.

## Open questions for the user
- None pending.

## Key decisions (and why)
- **Never refresh or write the token** (user rule). Refreshing rotates the refresh token and could log out Claude Code/OpenCode. So the expired-login state is unavoidable. We show cached numbers quietly and recover instantly via the credentials file watcher.
- **429 handling:** the endpoint is rate-limited per login, shared with Claude Code and other tools, and retrying inside the block extends it. We honor `Retry-After`, else back off 5→10→20→40→60 min. Manual refresh is blocked while limited and debounced to 30 s. The minimum poll is 2 min, default 5.
- **No dots on the pill** (user preference). Status shows as short amber text. Countdown labels replace `5h`/`7d` (the 5h label shows its reset clock time).
- **Start at login is on by default** (first run only; the user's later choice sticks).

## Architecture pointers
- **Windows:** `src/ClaudeUsageIsland.cs`, one file, C# 5 (built-in csc; no `$""`, `?.`, `nameof`, `=>` members, `out var`). `UsageStateMachine` is a pure reducer with generation tokens. Rendering is `PaintIsland` + `UpdateLayeredWindow`. Placement is an anchor point (edge by screen third/half).
- **Mac:** `mac/ClaudeUsageIsland.swift`, the same design in Swift/AppKit. It reads the token from the Keychain (`security find-generic-password -s "Claude Code-credentials" -w`) or `~/.claude/.credentials.json`.
- **Test hook:** setting `CLAUDE_USAGE_ISLAND_API_URL` (localhost only) points the app at a mock server, and `CLAUDE_CONFIG_DIR` switches the credentials folder. Both are used for local tests and CI.
- **Settings:** Windows `%APPDATA%\ClaudeUsageIsland\settings.ini`; Mac UserDefaults `io.github.jstruv-bot.ClaudeUsageIsland`. Includes `HideWhenLimitReached` (under `Show → Hide when limits reached`): hides the floating pill when any visible window is at `>= 100%` (not yet reset) and arms `resetUiTimer` to reappear 1 s after the earliest blocking reset time (keeping the tray/menu bar icon visible).

## Gotchas
- `Form.Bounds`/`Location` are stale for the layered window; use `WindowRect()` (`GetWindowRect`).
- Kill the app and `WaitForExit()` before building, or csc fails with CS0016 (exe locked).
- Screenshots: `SetProcessDPIAware()` + `BitBlt` with `CAPTUREBLT`. `CopyFromScreen` misses layered windows. The display is 1920×1200 at 150%.
- PowerShell `Get-Content`/`Set-Content` and `gh ... --notes` re-encode UTF-8 (e.g. `→`). Write release notes with the Write tool and pass `--notes-file`.
- The `gh` token has the `workflow` scope (needed to push `.github/workflows`).

## Useful commands
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1          # Windows build -> dist\
gh run list --repo jstruv-bot/ClaudeUsageIsland --limit 3       # Mac CI status
gh run download <id> -n smoke-screenshot -D <dir>                # CI screenshots
```
Local test scripts (not in repo): `%LOCALAPPDATA%\Temp\opencode\island.ps1` (screenshot/drag/hover) and `mock429.ps1` (mock usage server, `-AlwaysOk`).

## Files of interest
`src/ClaudeUsageIsland.cs`, `mac/ClaudeUsageIsland.swift`, `mac/build.sh`, `mac/Info.plist`, `mac/test/mock_usage.py`, `.github/workflows/mac.yml`, `build.ps1`, `README.md`.

## Log
- **2026-12-01, agy/Hydrogen:** Added `Show → Hide when limits reached` (`HideWhenLimitReached` setting, off by default) on both Windows (`SetWindowPos` `SWP_HIDEWINDOW`/`SWP_SHOWWINDOW` + `resetUiTimer`) and macOS (`NSPanel.orderOut`/`orderFrontRegardless` + `resetUiTimer`), plus `EffectivePercent` reset handling in the tray/status bar.
- **2026-12-01, OpenCode/Claude:** After a reboot the pill showed only "Login expired - open Claude Code" until OpenCode renewed the token. Added the snapshot cache plus a quiet dimmed render while `AuthExpired`, and 0% for windows already reset. Reviewed and kept the other session's Mac `.attrib` change. Verified on Windows with a fake `CLAUDE_CONFIG_DIR` + mock server (dimmed cache, instant recovery on credentials rewrite, 0% after reset). Verified in Mac CI (expired-cached screenshot). Pushed to branch `quiet-expired`, not merged.
- **2026-11-29, (another session):** Unified the polling state machine (Windows + Mac), Retry-After/backoff, credential watchers, wake recovery, 5h label as reset time. Released v1.3.1.
- **2026-11-28/29, OpenCode/Claude:** Countdown labels (v1.2.0), start at login by default (v1.3.0), first 429 fix with a mock-server test (Windows + Mac CI).
- **2026-11-27, OpenCode/Claude:** Drag-and-drop with Lock position, hover fix, no-dots status text, the context menu closes on outside click, README/LICENSE, the Mac port with CI, releases v1.0.0–v1.1.0.
