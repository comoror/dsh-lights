# Releasing

The strip checks for updates against a static manifest:

```
https://update.0310298.com/dsh-lights/version.json
```

Falling back to GitHub's release API only if that manifest is unreachable. A release is therefore **two** steps: publish the GitHub release, then publish the manifest that points at it.

## 1. Bump the version

`app/dsh-lights.csproj`:

```xml
<Version>0.2.0</Version>
```

The app reports this at runtime and compares it against the manifest.

## 2. Build and publish

```powershell
cd app
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
# app\bin\Release\net9.0-windows\win-x64\publish\dsh-lights.exe
```

Upload the asset **with the version in its name**, so a client never overwrites a build it might still be running:

```powershell
$v = '0.2.0'
Copy-Item .\app\bin\Release\net9.0-windows\win-x64\publish\dsh-lights.exe ".\$v\dsh-lights-$v.exe"
gh release create "v$v" ".\$v\dsh-lights-$v.exe#dsh-lights-$v.exe" `
  --title "v$v" --notes 'what changed'
```

## 3. Publish the manifest

In the [update](https://github.com/comoror/update) repo, edit `dsh-lights/version.json`:

```json
{
  "version": "0.2.0",
  "download_url": "https://github.com/comoror/dsh-lights/releases/download/v0.2.0/dsh-lights-0.2.0.exe",
  "sha256": "<sha256 of the uploaded exe>",
  "notes": "one line shown in the update dialog",
  "min_version": "0.0.0"
}
```

```powershell
(Get-FileHash .\dsh-lights-0.2.0.exe -Algorithm SHA256).Hash.ToLower()
```

Commit it. Cloudflare serves that repo as a static site; a push redeploys it and the change is live within a few minutes.

`download_url` must end in `.exe`: the app refuses to auto-download anything else, because the GitHub API fallback hands back a release *page* URL.

## 4. Verify

```powershell
curl https://update.0310298.com/dsh-lights/version.json
```

Then start an older build and confirm the strip reports `检查更新（v0.2.0 可用）` in its right-click menu. `GET http://127.0.0.1:17800/state` exposes the same verdict as `update: current=… latest=… behind=…` without touching the UI.

## Tests before publishing

`0.1.10` was published with nothing exercising its new rule. A plugin restart had been read as proof; it only rebuilt empty state. Do not repeat that.

```powershell
node plugin/test/blank-session.test.mjs
```

The plugin's Session rules run without a Harness: the tests drive the real module through a fake Cordis context and read the snapshots it would have pushed.

**A test that has never failed is decoration.** Before trusting a new one, run it against the previous release and confirm it fails there. Release tags exist only on the remote, so fetch them first, and run the old copy in a scratch directory:

```powershell
git fetch --tags --quiet
$old = git rev-parse 'v0.1.9^{commit}'
$scratch = Join-Path $env:TEMP 'dsh-lights-old\plugin'
New-Item -ItemType Directory -Force "$scratch\test" | Out-Null
git show "${old}:plugin/index.js" > "$scratch\index.js"
'{ "type": "module" }' | Set-Content "$scratch\package.json" -Encoding utf8
Copy-Item plugin\test\blank-session.test.mjs "$scratch\test\"
node "$scratch\test\blank-session.test.mjs"    # must fail
```

Do the extraction in PowerShell, not `cmd`: `cmd` treats `^` as an escape and silently resolves the tag to the wrong commit, which turns this check into a false pass.

For the app there is no harness yet, so a change is verified by rebuilding, launching the binary, and seeing the behaviour — `GET /state` and `focus.log` are the observation points. "The process is running" proves nothing.

Still untested, and wanted:

- the state machine's transitions (`running` → `waiting` → `done`) under approval and tool-call events
- the ack round trip: click → `openSession` → `POST /ack` → row greys, and the restore on `failed`
- the update download path (asset naming, checksum refusal, folder fallback)

## Checklist before committing

A release has failed this list before, so it is written down rather than remembered.

- **The tests pass, and they fail on the previous commit.** See above: a green run means nothing until it has been red once.
- **Open every image you generated.** Look at it, do not trust the script's exit code. A cover once shipped with its title cut off and its subtitle overlapping, because regenerating the icon reran a script whose copy of the drawing code was stale. If a script can write a file, only one script may own it.
- **`docs/cover.png` is 1280×640**, the GitHub social preview size, and its text sits inside the canvas.
- **The exe's version info matches the tag**: Explorer → Properties → Details, or
  ```powershell
  (Get-Item .\dsh-lights-0.2.0.exe).VersionInfo | Select-Object FileVersion, ProductVersion
  ```
- **The asset name carries the version** and the release page shows it.
- **The manifest's `sha256` equals the uploaded asset's**:
  ```powershell
  (Get-FileHash .\dsh-lights-0.2.0.exe -Algorithm SHA256).Hash.ToLower()
  gh release view v0.2.0 --json assets -q '.assets[0].digest'
  ```
- **`download_url` returns 200**, not a redirect to a page:
  ```powershell
  (Invoke-WebRequest <download_url> -Method Head).StatusCode
  ```
- **The working tree contains only what you meant**: `git status --short` before `git add -A`.

## Why not just the GitHub API

Unauthenticated GitHub API calls are capped at 60 per hour per IP, and everyone behind one NAT shares that budget. A tiny static JSON file has no such limit, can be cached at the edge, and carries the checksum and release notes the dialog needs.
