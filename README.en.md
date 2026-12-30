# DSH Lights

**English** · [中文](README.md)

[![Listed on dsh-plugin.org](https://dsh-plugin.org/badges/listed.svg)](https://dsh-plugin.org/plugins/comoror/dsh-lights)

## Overview

An always-on-top status strip for [DeepSeek Harness](https://github.com/deepseek-ai/dsh): one light per Session, so you can see who is running, who is waiting for you, and what just finished — without opening the app window.

[![The strip is a separate always-on-top window: one light per Session](docs/screenshot.png)](docs/screenshot.png)

*In use: the strip is its own window, always on top of every application, with one light per Session — a spinning ring means a turn is running, grey for a quiet Session, green for a turn that has finished and you have not looked at it yet (click for the full-size image).*

![DSH Lights](docs/cover.png)

Two pieces, deliberately separate:

| Piece | What it does |
|---|---|
| the repository root | A DSH bundle (`package.json`, `index.js`, `client.js`, `cordis.patch.yml`). Watches Session and Agent events, folds them into one state per Session, and pushes whole snapshots to `127.0.0.1:17800`. Its client half answers "the human clicked light X" by opening that Session. |
| `app/` | A WPF strip on Windows. Renders the snapshots, handles clicks, remembers where you put it. Unread notifications and read acknowledgements are saved locally; other live state follows the snapshots. |

## Lights

| Glyph | State | Meaning |
|---|---|---|
| 🌀 spinning 3/4 arc | `running` | a turn is open |
| 🟢 green | `done` | finished, you have not looked at it yet |
| 🟡 amber, blinking | `waiting` | a human decision is owed: an approval or a question |
| 🔴 red | `error` | the last turn failed |
| ⚫ grey | `idle` | known, quiet |

Clicking a light raises the DSH window and opens that Session. Once the DSH client confirms the open succeeded, the row turns grey to show it has been seen. If opening fails, it remains unread. Unread `done` / `waiting` / `error` rows never disappear because of time, quiet, disconnection, or later running turns, and are persisted in `notifications.json` across strip restarts. A new running turn may change the glyph, but it does not delete the original unread record; becoming `idle`, missing from a snapshot, or disconnecting restores that notification. Seen rows leave after 10 minutes, and read receipts survive disconnection; ordinary `idle` rows still follow the quiet rule.

A conversation that was created and never used gets no light for long: the plugin reads `sessionListMetadata.blank` from the Session projection and drops such a Session 30 seconds after its last event, because DSH itself omits blank Sessions from its list. Unread `done` / `waiting` / `error` notifications are exempt from this rule.

## Requirements

- Windows 10/11
- .NET 9 Desktop Runtime (for the prebuilt exe) or the .NET SDK to build
- DeepSeek Harness, Desktop or Web

## Install

**1. The DSH plugin.** npm is the short path; the repository works as a fallback:

```powershell
dsh plugin --profile desktop add dsh-lights-bridge
```

Pick the profile you actually run: **`desktop` for the DSH desktop app, `web` for `npx dsh web`**. Installed into the wrong profile the plugin never loads, and the strip reports `no DSH yet`.

Published to npm as [`dsh-lights-bridge`](https://www.npmjs.com/package/dsh-lights-bridge). Without the npm registry, install straight from this repository:

```powershell
dsh plugin --profile desktop add github:comoror/dsh-lights
```

Inside a DSH session with `plugin_manager` available, install the checkout instead:

```
plugin_manager action=install_bundle target=<absolute path to this repository>
```

Without those tools, open DSH → **Plugins** → **Add plugin** and point it at the repository. Changes apply live and survive restarts.

That is the whole installation. The plugin downloads the strip on first use — newest release into `%LOCALAPPDATA%\dsh-lights\`, checksum verified against the update manifest — and starts it. As long as the .NET 9 Desktop Runtime is installed, no second download is needed.

Prefer to run it yourself? Take `dsh-lights-<version>.exe` from [Releases](https://github.com/comoror/dsh-lights/releases) and launch it; the plugin detects the running strip and leaves it alone. Run it without the plugin and it says `no DSH yet — plugin installed?` rather than pretending to be idle.

## Using it

| Action | Effect |
|---|---|
| Click a light | raise DSH, open that Session, grey the row |
| Drag the whale + `DSH` block | move the strip; the position is remembered |
| Right-click anywhere | center at top / start with Windows / sound / finished sound / check for updates on start / check for updates / quit |
| Cue on `done` / `waiting` / `error` | **off by default**; enable from the right-click menu. The `done` cue can use its own short sound |

The interface follows the Windows display language (English or Chinese); `DSH_LIGHTS_LANG=en` or `=zh` forces one.

### Sounds

Silent by default: a fresh install makes no noise, and the `Sound` checkbox in the right-click menu opts in. The preference is stored in `%LOCALAPPDATA%\dsh-lights\sound.txt`.

`Finished sound` changes only the cue played when a turn finishes (`done`); waiting and error keep their existing cues. You can choose:

- `Default (tada)`
- `Short cues`: Light tap (0.2s), Ding (0.4s), Default short (0.4s), Chord (0.7s), Restore cue (0.9s), Balloon (1.0s), Chimes (1.2s), Notify (1.3s), System notify (1.3s)
- `Custom audio file…`: your own WAV or MP3

Choosing a sound previews it immediately, and `Preview` plays it again. The choice is saved in `%LOCALAPPDATA%\dsh-lights\done-sound.txt`. The old Windows ringtones have been removed; anyone who had chosen `Ring01` – `Ring10` is migrated to Ding (0.4s).

| Transition | Cue | Fallback if the WAV is missing |
|---|---|---|
| → `done` | `%WINDIR%\Media\tada.wav` by default, or any short cue chosen under Finished sound | synthesised 587 Hz ping |
| → `waiting` | `%WINDIR%\Media\Windows Exclamation.wav` | synthesised 660→990 Hz |
| → `error` | `%WINDIR%\Media\Windows Critical Stop.wav` | synthesised 520→392→294 Hz |

Windows cues are referenced at runtime, not bundled: no Microsoft audio ships in this repo. Why not `MessageBeep`: sound schemes routinely map several events to the same WAV (on the author's machine `Asterisk` and `Exclamation` were literally the same file), so "finished" and "needs your decision" would sound identical. Playing a specific WAV is deterministic; the synthesised fallback keeps the three cues distinguishable on trimmed installs.

Cues are debounced to one per 2 seconds, so several lanes finishing together do not become a machine gun.

State lives in `%LOCALAPPDATA%\dsh-lights\` (`window.txt`, `sound.txt`, `done-sound.txt`, `notifications.json`). Deleting `window.txt` only resets the position; deleting `notifications.json` clears local unread and acknowledgement state.

If `notifications.json` is corrupt or temporarily unreadable, the strip still starts but never overwrites that file during the current run. When there are many unread lanes, the strip wraps and scrolls vertically within the work area instead of pushing lanes off the screen.

## Build

```powershell
cd app
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
# app\bin\Release\net9.0-windows\win-x64\publish\dsh-lights.exe
```

Swap `--self-contained false` for `true` to ship a runtime-free ~150 MB build. Change `Scale` at the top of `MainWindow.xaml.cs` to resize the whole strip.

## Publishing

Releases publish themselves. Pushing a `v*` tag runs the `publish` workflow, which uses npm [trusted publishing](https://docs.npmjs.com/trusted-publishers): GitHub proves the workflow's identity with an OIDC token, so no npm token is stored and nobody types a one-time password. The workflow skips versions that are already on the registry, so retagging cannot fail a build.

That trust is configured once on npmjs.com (**package → Settings → Trusted publishing**) against this repository and the workflow file name; renaming `.github/workflows/publish.yml` breaks publishing until the npm side is updated.
## Tests

The plugin's Session rules are testable without a Harness: the test drives the real module through a fake Cordis context and reads the snapshots it would have pushed.

```powershell
npm test
```

The tests cover blank Sessions, Harness reconciliation, unread notifications surviving long quiet periods, the client echoing open-request ids, and stale update manifests never downgrading a newer local strip. `blank-session.test.mjs` fails against the version that shipped a ghost light for a conversation nobody had prompted, which is the point of keeping it.

## Protocol

The strip is a dumb renderer over a tiny local HTTP surface:

| Endpoint | Caller | Purpose |
|---|---|---|
| `POST /snapshot` | plugin host half | full state snapshot |
| `POST /host-ready` | plugin host half | handshake |
| `GET /pending` | plugin client half | take the clicked Session id and request id |
| `POST /ack` | plugin client half | report success with the Session and request ids |
| `GET /state` | you | current lights, pending id, focus trace |
| `GET /diag` | you | what the strip sees of the DSH processes |
| `GET /selftest` | you | write access, probed per directory |
| `GET /focus` | you | run the raise-window logic without a click |

## Updates

Once a day the strip reads a small static manifest, `https://update.0310298.com/dsh-lights/version.json`, and compares its `version` against the running build. If a newer one exists it asks, downloads the build into your Downloads folder as `dsh-lights-<version>.exe`, verifies the SHA-256 from the manifest, then exits and starts the new copy.

Nothing is overwritten: every build keeps its version in the file name, so a bad download can never damage the copy that is running, and rolling back is just starting the older file. If the SHA-256 does not match, the file is deleted and nothing starts.

The check runs at most once per day (a manual check from the menu is always allowed) and falls back to the GitHub release API only if the manifest is unreachable. Unauthenticated GitHub API calls are capped at 60/hour per IP, shared by everyone behind the same NAT — that is why the manifest exists. `GET http://127.0.0.1:17800/state` reports the verdict as `update: current=… latest=… behind=…`.

Release procedure: [docs/releasing.md](docs/releasing.md).

## Known limits

- Windows only. The strip is WPF and uses Win32 for the always-on-top, no-taskbar behaviour.
- A turn already running when the plugin mounts does not appear until its next event: the plugin learns state from the live feed and deliberately does not replay the Session log.
- Raising DSH depends on the window being restorable; a window minimised to tray by another tool may still need one manual click.
- Subagent Sessions are folded into their parent and never get their own light.
- If a Session is deleted or archived in DSH before its notification has been confirmed as read, the strip keeps that unread notification rather than treating a missing snapshot as read.

## License

MIT. The whale mark is DeepSeek's own artwork, extracted from the DSH favicon; it is used here only to label the strip.

## Marketplace listing

本项目授权 [DSH Plugin](https://dsh-plugin.org/) 收录本仓库，并在该站展示插件信息。

This project authorises [DSH Plugin](https://dsh-plugin.org/) to list this repository and display its plugin information on that site.
