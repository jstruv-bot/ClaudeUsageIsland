# Handoff: Claude Usage Island

**Goal:** a tiny always-on-top pill (Windows + macOS) showing Claude usage limits (5-hour session, 7-day weekly, per-model weekly) from Claude Code's login, plus a second Google Antigravity (`agy`) row. Public repo: https://github.com/jstruv-bot/ClaudeUsageIsland (MIT). User-facing docs: `README.md`; release notes on GitHub Releases.

## Current state
- **Branch:** `main`, prepared locally as **v1.6.0** (`mac/Info.plist` bumped to `1.6.0`, clean unpatched `dist\ClaudeUsageIsland.exe` verified with `--unit-test`, updated screenshots `docs/screenshot.png` + `docs/screenshot-expanded.png`, `README.md`, and `dist\release-notes-v1.6.0.md`).
- **Windows OAuth 429 & Refresh Hardening (`8ba1e59`):**
  - Sends `claude-code/<version>` `User-Agent`, watches `~/.claude/projects` for live Claude Code activity (2 min debounce) with a 12 min minimum idle poll floor for Claude, performs race-free single-flight OAuth token refresh under `.credentials.refresh.lock` (adopting already-rotated tokens and atomically preserving `refreshToken` and sibling keys), caps `429` backoff at `5→10→15 min` with honest `Rate limited` badge logic, and allows manual refresh during cooldown (10 s debounce).
  - Built-in `--unit-test <out>` (18 checks) and `--smoke-test <out>` CLI modes.
- **Antigravity integration:**
  - Dual independent `UsageState` machines (`ProviderProfile.Claude` + `ProviderProfile.Antigravity`) sharing `UsageStateMachine`.
  - `AgyClient` runs `agy usage --output-format json` (`%LOCALAPPDATA%\agy\bin\agy.exe` / `PATH` on Windows; `/opt/homebrew/bin/agy`, `/usr/local/bin/agy`, `~/.local/bin/agy`, `PATH` on Mac; 20s timeout + cancellation), converts `remaining_fraction` to `% used`, and orders `5h` before `weekly` (extra provider groups gated by `ShowAgyModels`, off by default, stack downward as their own Antigravity-green sub-row with the Claude icon; keys `agy_extra_<N>:five_hour` / `:seven_day`).
  - `Show → Claude` and `Show → Antigravity (agy)` (`ShowAntigravity` auto-defaults to `AgyClient.ResolveBinary() != null` unless explicitly toggled).
  - 2-row pill: Claude top row (orange tint `#D97757` alpha 34 + tight-cropped official Claude starburst icon), Antigravity bottom row (Gemini green tint `#34A853` alpha 30 + tight-cropped official Google Antigravity A-arch icon), borderless outer edges, column-aligned across rows, connected left-aligned stepped contour when row widths differ; dual concentric tray/menu bar rings; per-row `HideWhenLimitReached`; continuous `Size` slider (`50%–200%`, `SizePercent`, migrating legacy `Small`/`Medium`/`Large`).
  - Caches: `last-usage.txt` / `last-usage-agy.txt` (Windows) and `LastUsage` / `LastUsageAgy` (Mac).
- **System (CPU & RAM) row:**
  - `ProviderId.System` + `SystemMetrics` sampler (Win32 `GetSystemTimes` + `GlobalMemoryStatusEx` on Windows; Mach `host_statistics(HOST_CPU_LOAD_INFO)` + `host_statistics64(HOST_VM_INFO64)` on macOS, cached `mach_host_self()`), sampling every 2 s (250 ms initial delta) into a 45-sample rolling history for inline CPU & RAM sparkline area graphs (`ShowSystem`, `ShowCpu`, `ShowRam`, `ShowSystemGraphs`, `TopProvider` supports `"System"`).
  - Light pink tint (`#F9A8D4` alpha 36) + vector CPU chip icon, unified column visual width (`colVisualW`), N-row stepped contour & multi-seam dividers, hover details (`avg X% - peak Y%` for CPU, `used / total GB` for RAM), never hidden by `HideWhenLimitReached`, and cached Windows tray `HICON` updates.
- **Windows build:** `dist\ClaudeUsageIsland.exe` is built and verified after the final C# edit.
- **Mac:** CI only (no Mac here). Verified in CI (`47913858088`): compiles with zero warnings, smoke launch, 429/Retry-After mock test (`71.4s`), dual-row test (`Claude` + mock `agy`), expired-login cached render, and `ClaudeUsageIsland-mac.zip` attached to `v1.4.0`. Never run on a real Mac with a real login.

## Next steps
1. Untested on real hardware: multi-monitor, click-through, menu click-toggling `Show → Claude / Antigravity`, and Mac drag/hover/menus/Open at Login.

## Open questions for the user
- None pending.

## Key decisions (and why)
- **Token refresh strategy:** On **Windows**, single-flight OAuth refresh under `.credentials.refresh.lock` re-reads disk after acquiring the lock (adopting tokens already rotated by Claude Code/OpenCode) and atomically merges while preserving `refreshToken` and sibling JSON keys. On **macOS**, credentials remain read-only from Keychain (showing cached numbers quietly when expired and recovering via watcher).
- **429 handling:** the endpoint is rate-limited per login, shared with Claude Code and other tools. On Windows, Claude uses a 12 min idle poll floor paired with `~/.claude/projects` activity polling (2 min debounce), honors `Retry-After` (else backs off 5→10→15 min), and allows manual refresh (10 s debounce). On macOS, it honors `Retry-After` (else backs off 5→10→20→40→60 min) and blocks manual refresh during cooldown.
- **No dots on the pill** (user preference). Status shows as short amber text. `5h` session labels automatically count down in hours/minutes in Island mode; `Countdown labels` also replaces `7d` with time remaining and prefixes Number-only mode.
- **Start at login is on by default** and persisted (`StartWithWindows` on Windows, `OpenAtLogin` on macOS) so startup stays registered unless turned off in the menu or settings.

## Architecture pointers
- **Windows:** `src/ClaudeUsageIsland.cs`, one file, C# 5 (built-in csc; no `$""`, `?.`, `nameof`, `=>` members, `out var`). `UsageStateMachine` is a pure reducer with generation tokens. Rendering is `PaintIsland` + `UpdateLayeredWindow`. Placement is an anchor point (edge by screen third/half).
- **Mac:** `mac/ClaudeUsageIsland.swift`, the same design in Swift/AppKit. It reads the token from the Keychain (`security find-generic-password -s "Claude Code-credentials" -w`) or `~/.claude/.credentials.json`.
- **Test hook:** setting `CLAUDE_USAGE_ISLAND_API_URL` (localhost only) points Claude requests at a mock server, `CLAUDE_CONFIG_DIR` switches the Claude credentials folder, and `CLAUDE_USAGE_ISLAND_AGY_BIN` / `CLAUDE_USAGE_ISLAND_AGY_CMD` override the `agy` binary/command for tests and CI.
- **Settings:** Windows `%APPDATA%\ClaudeUsageIsland\settings.ini`; Mac UserDefaults `io.github.jstruv-bot.ClaudeUsageIsland`. Includes `HideWhenLimitReached` (under `Show → Hide when limits reached`): hides the floating pill when any visible window is at `>= 100%` (not yet reset) and arms `resetUiTimer` to reappear 1 s after the earliest blocking reset time (keeping the tray/menu bar icon visible).

## Gotchas
- `Form.Bounds`/`Location` are stale for the layered window; use `WindowRect()` (`GetWindowRect`).
- Kill the app and `WaitForExit()` before building, or csc fails with CS0016 (exe locked). Do not leave `ClaudeUsageIsland.exe` running from sandboxed shells (`exebox-*` desktops); the single-instance mutex is scoped per Win32 Desktop (`ClaudeUsageIsland_SingleInstance_<desktop>`), with a `ClaudeUsageIsland_Wake` broadcast on duplicate launch.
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
- **2026-12-18, agy/Carbon:** Refreshed GitHub documentation and visual assets for **v1.6.0**: rendered current 1.5x HiDPI screenshots directly from `PaintIsland` (`docs/screenshot.png` default 3-row pill + `docs/screenshot-expanded.png` hover-expanded multi-provider view with seamless Antigravity Claude/GPT sub-row and countdown labels), updated `README.md` (screenshots, ~132 KB Windows exe size, live 5h session countdowns, Windows single-flight OAuth refresh & `~/.claude/projects` activity polling vs. macOS read-only Keychain behavior, tag-gated macOS CI), bumped `mac/Info.plist` to `1.6.0`, drafted `dist\release-notes-v1.6.0.md`, and verified clean unpatched `dist\ClaudeUsageIsland.exe` build + 18/18 `--unit-test` checks. Kept commit strictly local with `[skip ci]` per air-gapped `C:\dev\*` workspace policy.
- **2026-12-09, agy/Carbon:** Added System (CPU & RAM) provider-style row with live 45-sample sparkline area graphs on Windows (`GetSystemTimes` + `GlobalMemoryStatusEx`) and macOS (Mach `host_statistics` + `host_statistics64`), vector CPU chip icon, sky-blue row tint, unified column visual width aligning bars and graphs across rows, generalized N-row stepped contour and multi-seam dividers, hover details (CPU avg/peak, RAM GB used/total), `Show → System (CPU & RAM)` / `CPU usage` / `RAM usage` / `CPU & RAM graphs` / `Top row → System`, and Windows tray `HICON` visual-key caching. Verified Windows build, live `SystemMetrics` counters, and 4 offscreen visual renders (3-row, expanded, system-only, 3-row stepped).
- **2026-12-09, agy/Carbon:** Added `ShowAgyModels` (default `false`) and `TopProvider` (`Show → Top row`), connected left-aligned stepped 2-row island when row widths differ with click-through/hover hit-testing (`hitBands` on Windows, `hitTest`/`cursorOverPill` on macOS), single-pass `CellLayout` measurement, outer/inner tray & menu bar ring ordering matching `TopProvider` (with `seven_day` fallback), atomic `settings.ini` / `last-usage*.txt` writes with field sanitization, Windows `DisplaySettingsChanged` DPI refresh and `BuildMenu` item disposal, and `OnAppLaunched` rate-limit preservation.
- **2026-12-07, agy/Hydrogen:** Added Google Antigravity (`agy`) usage row on Windows + macOS (dual `UsageState` + `ProviderProfile`, `AgyClient` running `agy usage --output-format json`, Claude orange / Gemini green row tints + tight-cropped 64×64 official Claude & Antigravity PNG icons embedded in both binaries, borderless edges, column-aligned rows, dual concentric tray/menu bar rings, per-row `HideWhenLimitReached`, `Show → Claude / Antigravity (agy)`, continuous `Size` slider `50%–200%`, Windows tray left-click opens menu, persisted `StartWithWindows`/`OpenAtLogin` startup setting, and dual-row Mac CI test). Verified Windows build, live `agy` fetch + `last-usage-agy.txt` cache, startup `Run` key restoration (`StartWithWindows=True`), unit checks (`UnitCheck.exe`), menu/slider dropdown check (`MenuShowTest.exe`), and rendered pill checks (`render_check3.png`–`render_check5.png`); verified Mac CI (`47913858088`: zero warnings, smoke, 429, dual-row, expired-cached) and published **v1.4.0** with `ClaudeUsageIsland.exe` + `ClaudeUsageIsland-mac.zip`.
- **2026-12-01, agy/Hydrogen:** Added `Show → Hide when limits reached` (`HideWhenLimitReached` setting, off by default) on both Windows (`SetWindowPos` `SWP_HIDEWINDOW`/`SWP_SHOWWINDOW` + `resetUiTimer`) and macOS (`NSPanel.orderOut`/`orderFrontRegardless` + `resetUiTimer`), plus `EffectivePercent` reset handling in the tray/status bar. Merged `quiet-expired` → `main`, bumped `mac/Info.plist` to `1.3.2`, and published release `v1.3.2`.
- **2026-12-01, OpenCode/Claude:** After a reboot the pill showed only "Login expired - open Claude Code" until OpenCode renewed the token. Added the snapshot cache plus a quiet dimmed render while `AuthExpired`, and 0% for windows already reset. Reviewed and kept the other session's Mac `.attrib` change. Verified on Windows with a fake `CLAUDE_CONFIG_DIR` + mock server (dimmed cache, instant recovery on credentials rewrite, 0% after reset). Verified in Mac CI (expired-cached screenshot). Pushed to branch `quiet-expired`, not merged.
- **2026-11-29, (another session):** Unified the polling state machine (Windows + Mac), Retry-After/backoff, credential watchers, wake recovery, 5h label as reset time. Released v1.3.1.
- **2026-11-28/29, OpenCode/Claude:** Countdown labels (v1.2.0), start at login by default (v1.3.0), first 429 fix with a mock-server test (Windows + Mac CI).
- **2026-11-27, OpenCode/Claude:** Drag-and-drop with Lock position, hover fix, no-dots status text, the context menu closes on outside click, README/LICENSE, the Mac port with CI, releases v1.0.0–v1.1.0.
