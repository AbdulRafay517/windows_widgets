# Lock screen widgets

Two small (1x1) Windows 11 widgets for the lock screen, served by one packaged C# widget provider:

- **Commit or It Didn't Happen** (GitHub contributions): the last 17 weeks of contributions as a grid, with the total and the current streak.
- **Tokens Until I Have to Think** (AI agent quotas): Claude Code, Codex and Antigravity. Each provider row shows every window its API reports, each with a mini bar for the percent left. The row header shows the tightest window and the countdown to its reset. Bars are green above 40%, amber from 15–40%, red below 15%. A `*` and dimmed bars mark a value that is stale.
  - Claude: `5h`, `Wk`, plus per-model weekly limits such as `Fable` (from `limits`).
  - Codex: whatever the plan has. Paid plans show `5h` and `Wk`; the free plan shows a single `30d`.
  - Antigravity: Gemini `5h`/`Wk` and other models (Claude/GPT) `O5h`/`OWk`. When the summary omits Gemini, its 5h window is derived from per-model buckets, the same way agy-usage does it.

Both widgets are Adaptive Cards whose text is drawn by the host, so it follows the theme and stays crisp. Images are used only where cards can't express the visual:
- the contribution grid, because cards can't show GitHub's five-step green scale;
- each quota bar, a 300×8 strip that stretches to the card width, because container styles only paint pale tints.

One package registers both widgets, and each is pinned separately.

## Install

Prerequisites: Developer Mode on (Settings > System > Advanced), the .NET 10 SDK, and Windows App Runtime 2.7.

```sh
# from WSL
powershell.exe -ExecutionPolicy Bypass -File "$(wslpath -w widgets/lockscreen/install.ps1)" -GitHubToken "$(gh auth token)"
```

Then go to Settings > Personalization > Lock screen > Widgets > Add, and add "Commit or It Didn't Happen" and "Tokens Until I Have to Think".

`-PreviewOnly` builds the provider and runs the self-checks without registering the package. It writes each widget's `*.template.json` and `*.data.json` into `%LOCALAPPDATA%\LockWidgets\app\Assets`; paste both into the [Adaptive Cards Designer](https://adaptivecards.microsoft.com/designer) to preview a card. To uninstall, run `Get-AppxPackage LockWidgets | Remove-AppxPackage`.

## Data sources

| Widget row | Source | Credential |
| --- | --- | --- |
| GitHub | GraphQL `contributionCalendar` | Credential Manager `LockWidgets:github` (from `-GitHubToken`) or `GITHUB_TOKEN` |
| Claude | `api.anthropic.com/api/oauth/usage` | `.claude\.credentials.json`; Windows or WSL, whichever token is still valid |
| Codex | `chatgpt.com/backend-api/wham/usage` (if .NET's TLS handshake is reset, the GET is retried through Windows `curl.exe`, with headers passed on stdin) | `.codex\auth.json`; Windows or WSL, whichever has the most recent `last_refresh` |
| Antigravity | `daily-cloudcode-pa…/v1internal:retrieveUserQuotaSummary` (User-Agent `antigravity-cli`) | agy's login in Credential Manager (`gemini:antigravity`), read only |

The Antigravity endpoint and User-Agent are the same ones the [antigravity-usage](https://github.com/o-fgungor/antigravity-usage) GNOME extension uses. When agy's stored access token has expired, the provider gets a short-lived token from agy's refresh token and keeps it in memory only. To do that it uses agy's public OAuth client. `install.ps1` copies that client from `agy.exe` into `LockWidgets:agy-client` so it never lands in this repo.

The WSL home is written to `config.json` next to the exe. Delete `wslHome` from that file if you don't want the provider to touch `\\wsl.localhost`: reading that path boots WSL if it isn't running.

## Refresh

The provider fetches every source every 2 minutes. It also fetches immediately on session lock, on resume from sleep, and when a widget comes on screen with data older than 2 minutes. While a widget is on screen (the host has called Activate but not yet Deactivate), its "Refresh in Ns" line is pushed once a second. The countdown stops when the board closes. Card images are built once per fetch, and each tick only changes the countdown text.

A source that answers HTTP 429 is skipped for 10 minutes, so the 2-minute cadence can't keep a rate limit tripped. If one source fails, that row falls back to its last good value from `%LOCALAPPDATA%\LockWidgets\cache.v2.json`, shown dimmed. Errors are logged to `log.jsonl` in the same folder, with the root exception and stack trace.

`install.ps1` re-registers the package in place, so pinned widgets survive a reinstall. Never use `Remove-AppxPackage` to update the package: uninstalling deletes every pinned widget.
