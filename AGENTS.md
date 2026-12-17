# Agent Instructions — ClaudeUsageIsland

## GitHub Actions Quota Conservation Policy

- **Local-First Verification:** Run builds (`powershell -ExecutionPolicy Bypass -File .\build.ps1`), unit tests, and visual/smoke checks locally before committing or pushing.
- **Batched Pushes:** Batch verified changes into a single push instead of pushing incremental trial-and-error micro-commits.
- **`[skip ci]` on Non-Release Commits:** Append `[skip ci]` to commit messages for WIP, refactor, comment, workflow-housekeeping, or documentation commits.
- **Zero `macos-*` / `windows-*` Runs on Routine Commits:** Never run `macos-*` (~10x multiplier) or `windows-*` (~2x multiplier) jobs on routine branch pushes or PRs. Gate all `macos-*` and `windows-*` build/release workflows strictly to version tags (`on: push: tags: ['v*']`) or manual `workflow_dispatch` (`if: startsWith(github.ref, 'refs/tags/v') || github.event_name == 'workflow_dispatch'`). Avoid duplicate `release: [published]` triggers alongside tag pushes.
- **Mandatory Workflow Guardrails:** Every `.github/workflows/*.yml` file must include:
  - Top-level `concurrency` with `group: ${{ github.workflow }}-${{ github.ref }}` and `cancel-in-progress: true`.
  - Job-level `timeout-minutes: 10` (max `15`) on every job.
  - No broad `on: push` triggers across all branches; routine Linux CI (if added) must trigger only on `pull_request` to `main` (or `push` to `main` with `paths-ignore: ['**.md', 'docs/**', 'LICENSE', '.gitignore']`) plus `workflow_dispatch`.
  - No high-frequency `schedule:` crons without a lightweight `< 5s` pre-check and dependency caching.
