# Build, preview and register the Lock Widgets provider (run from Windows PowerShell or via powershell.exe from WSL).
#   powershell.exe -ExecutionPolicy Bypass -File install.ps1 -GitHubToken "$(gh auth token)"
#   -PreviewOnly   build + render PNGs into $app\Assets without registering the package
param([string]$GitHubToken, [switch]$PreviewOnly)
$ErrorActionPreference = 'Stop'
$app = "$env:LOCALAPPDATA\LockWidgets\app"

if (-not $PreviewOnly -and (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock' -EA SilentlyContinue).AllowDevelopmentWithoutDevLicense -ne 1) {
    throw 'Developer Mode is off. Enable it in Settings > System > Advanced > Developer Mode, then rerun.'
}

if ($GitHubToken) { cmdkey /generic:LockWidgets:github /user:github /pass:$GitHubToken | Out-Null }

# agy's public OAuth client (lets the provider renew Antigravity tokens while agy is idle). Kept out of the repo.
$agy = "$env:LOCALAPPDATA\agy\bin\agy.exe"
if ((Test-Path $agy) -and -not (cmdkey /list:LockWidgets:agy-client | Select-String 'Target:')) {
    $text = [IO.File]::ReadAllText($agy, [Text.Encoding]::GetEncoding(28591)) # Latin-1; PS 5.1 lacks Encoding.Latin1
    $ids = [regex]::Matches($text, '1071006060591-[a-z0-9]+\.apps\.googleusercontent\.com') | % Value | select -Unique
    $secrets = [regex]::Matches($text, 'GOCSPX-[A-Za-z0-9_-]{28}') | % Value | select -Unique
    $text = $null
    # Several clients are embedded; store every id/secret pair, the provider keeps the one that refreshes.
    $pairs = ($ids | % { $id = $_; $secrets | % { "$id+$_" } }) -join ',' # cmdkey mangles spaces
    if ($pairs) { cmdkey /generic:LockWidgets:agy-client /user:agy /pass:$pairs | Out-Null }
}

# Never Remove-AppxPackage here: uninstalling deletes every pinned instance of these widgets.
# Re-registering the same loose layout below updates the package in place and keeps the pins.
Get-Process LockWidgets -EA SilentlyContinue | Stop-Process -Force

dotnet publish "$PSScriptRoot\src\LockWidgets.csproj" -c Release -o $app -nologo -v q
if ($LASTEXITCODE) { throw 'dotnet publish failed' }
Copy-Item "$PSScriptRoot\package\AppxManifest.xml" $app -Force

# Claude/Codex creds may live in WSL; the provider checks both and uses the freshest.
$wslHome = (wsl.exe -e sh -c 'wslpath -w ~' 2>$null) -join ''
@{ wslHome = $(if ($wslHome) { $wslHome.Trim() } else { $null }) } | ConvertTo-Json | Set-Content "$app\config.json"

# Renders live PNGs (also the package icon + picker screenshots) and runs the self-checks.
$p = Start-Process "$app\LockWidgets.exe" -ArgumentList '--preview', "`"$app\Assets`"" -Wait -PassThru
if ($p.ExitCode) { throw "preview failed ($($p.ExitCode)); see $env:LOCALAPPDATA\LockWidgets\log.jsonl" }
Get-Content "$app\Assets\snapshot.json"

if ($PreviewOnly) { return }
Add-AppxPackage -Register "$app\AppxManifest.xml" -ForceApplicationShutdown
Get-AppxPackage LockWidgets | select Name, Version, InstallLocation
"Registered. Settings > Personalization > Lock screen > Widgets > Add: `"Commit or It Didn't Happen`" and `"Tokens Until I Have to Think`"."
