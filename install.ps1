param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist/runtime'),
    [string]$NodePath,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$CodexHome = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
if (!(Test-Path -LiteralPath $CodexHome -PathType Container)) { throw 'Open Codex once to create its local configuration directory.' }
$CodexHome = (Resolve-Path -LiteralPath $CodexHome).ProviderPath
$project = (Resolve-Path -LiteralPath $PSScriptRoot).ProviderPath.TrimEnd('\')
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (!$OutputDirectory.StartsWith($project + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose an output directory under the SessionBell project.'
}
$nodeFile = Join-Path $OutputDirectory 'node-path.txt'
if (!$NodePath -and (Test-Path -LiteralPath $nodeFile -PathType Leaf)) {
    $savedNode = [IO.File]::ReadAllText($nodeFile).Trim()
    if ($savedNode -and (Test-Path -LiteralPath $savedNode -PathType Leaf)) { $NodePath = $savedNode }
}
if (!$NodePath) { $NodePath = (Get-Command node.exe -CommandType Application).Source }
$NodePath = (Resolve-Path -LiteralPath $NodePath).ProviderPath
$config = Join-Path $CodexHome 'config.toml'
$notifier = Join-Path $OutputDirectory 'notify.cjs'
$staged = Join-Path $CodexHome ('.config.sessionbell-' + [guid]::NewGuid().ToString('N') + '.tmp')

try {
    if ((Test-Path -LiteralPath $config) -and ((Get-Item -LiteralPath $config -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The Codex configuration is a filesystem link. Configure its target explicitly.'
    }
    $planText = & $NodePath (Join-Path $PSScriptRoot 'codex-notify-config.cjs') $config $staged $NodePath $notifier (Join-Path $CodexHome 'session_index.jsonl')
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the existing Codex notification configuration.' }
    $plan = $planText | ConvertFrom-Json
    if ($plan.installed -and $plan.installed -ine $notifier) {
        Write-Output "Codex is already connected to SessionBell at $($plan.installed)."
        return
    }

    $pet = Join-Path $OutputDirectory 'desktop-pet/VoicePet.exe'
    $player = Join-Path $OutputDirectory 'desktop-pet/VoicePlayer.exe'
    if (@($pet, $player, $notifier, $nodeFile).Where({ !(Test-Path -LiteralPath $_ -PathType Leaf) }).Count) {
        & (Join-Path $PSScriptRoot 'build.ps1') -OutputDirectory $OutputDirectory -NodePath $NodePath | Out-Null
    }

    if (!$plan.installed) {
        if ($plan.hash) {
            $current = Get-FileHash -LiteralPath $config -Algorithm SHA256
            if ($current.Hash -ine $plan.hash) { throw 'Codex configuration changed during installation. Run the installer again.' }
            [IO.File]::Replace($staged, $config, [NullString]::Value)
        } else {
            [IO.File]::Move($staged, $config)
        }
        Write-Output 'SessionBell is connected to local Codex. A running Codex app may need to be reopened before it uses the new hook.'
    } else {
        Write-Output 'SessionBell is already connected to local Codex.'
    }

    if (!$NoLaunch) { Start-Process -FilePath $pet }
} finally {
    if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged -Force }
}
