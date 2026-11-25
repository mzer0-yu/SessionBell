param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist/SessionBell'),
    [string]$NodePath
)

$ErrorActionPreference = 'Stop'
if (!$NodePath) { $NodePath = (Get-Command node.exe -CommandType Application).Source }
$NodePath = (Resolve-Path -LiteralPath $NodePath).Path
& $NodePath --no-warnings -e "require('node:sqlite');"
if ($LASTEXITCODE -ne 0) { throw 'Node.js with node:sqlite is required. Use Node.js 24 LTS.' }

$csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (!(Test-Path -LiteralPath $csc -PathType Leaf)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
}
if (!(Test-Path -LiteralPath $csc -PathType Leaf)) { throw '.NET Framework 4.8 compiler was not found.' }

$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$desktop = Join-Path $OutputDirectory 'desktop-pet'
[void][IO.Directory]::CreateDirectory($desktop)
$pet = Join-Path $desktop 'VoicePet.exe'
$player = Join-Path $desktop 'VoicePlayer.exe'
& $csc /nologo /codepage:65001 /target:winexe /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Accessibility.dll "/out:$pet" (Join-Path $PSScriptRoot 'desktop-pet/VoicePet.cs')
if ($LASTEXITCODE -ne 0) { throw 'Could not build the desktop widget.' }
& $csc /nologo /codepage:65001 /target:exe /optimize+ "/out:$player" (Join-Path $PSScriptRoot 'desktop-pet/VoicePlayer.cs')
if ($LASTEXITCODE -ne 0) { throw 'Could not build the playback helper.' }

foreach ($relative in 'notify.cjs', 'VERSION', 'LICENSE', 'model-auditions/speak.py', 'qwen/speak.py', 'kokoro/speak.py') {
    $target = Join-Path $OutputDirectory $relative
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $relative) -Destination $target
}
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'node-path.txt'), $NodePath, [Text.UTF8Encoding]::new($false))

$opacity = Join-Path $OutputDirectory 'opacity.txt'
if (!(Test-Path -LiteralPath $opacity)) { [IO.File]::WriteAllText($opacity, '80' + [Environment]::NewLine) }

$stopOnRead = Join-Path $OutputDirectory 'stop-on-read.txt'
if (!(Test-Path -LiteralPath $stopOnRead)) { [IO.File]::WriteAllText($stopOnRead, '1' + [Environment]::NewLine) }

$notify = Join-Path $OutputDirectory 'notify.cjs'
Write-Output "Open $pet to launch SessionBell."
Write-Output ('notify = ' + (ConvertTo-Json -InputObject @($NodePath, $notify) -Compress))
