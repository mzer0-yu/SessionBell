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
$layoutDefaults = Join-Path $PSScriptRoot 'desktop-pet/layout.json'
& $csc /nologo /codepage:65001 /target:winexe /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Accessibility.dll /r:System.Web.Extensions.dll "/resource:$layoutDefaults,SessionBell.Layout" "/out:$pet" (Join-Path $PSScriptRoot 'desktop-pet/VoicePet.cs')
if ($LASTEXITCODE -ne 0) { throw 'Could not build the desktop widget.' }
& $csc /nologo /codepage:65001 /target:exe /optimize+ "/out:$player" (Join-Path $PSScriptRoot 'desktop-pet/VoicePlayer.cs')
if ($LASTEXITCODE -ne 0) { throw 'Could not build the playback helper.' }

foreach ($relative in 'notify.cjs', 'VERSION', 'LICENSE', 'model-auditions/speak.py', 'model-auditions/m5_stream.py', 'qwen/speak.py', 'kokoro/speak.py') {
    $target = Join-Path $OutputDirectory $relative
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $relative) -Destination $target
}
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'node-path.txt'), $NodePath, [Text.UTF8Encoding]::new($false))

# The optional M5 runtime only needs SciPy when the reference sample rate differs.
$m5Runtime = Join-Path $OutputDirectory 'model-auditions/M5-TTS/infer_onnx.py'
if (Test-Path -LiteralPath $m5Runtime -PathType Leaf) {
    $inferCode = [IO.File]::ReadAllText($m5Runtime)
    $scipyImport = [regex]'(?m)^from scipy\.signal import resample_poly\r?\n'
    $resampling = [regex]'(?m)^    if sr != sample_rate:(\r?\n)(        divisor = gcd\(sr, sample_rate\)\r?\n        audio = resample_poly\(audio, sample_rate // divisor, sr // divisor\)\.astype\(np\.float32\))'
    if ($scipyImport.Matches($inferCode).Count -eq 1 -and $resampling.Matches($inferCode).Count -eq 1) {
        $lazyImport = $resampling.Replace($scipyImport.Replace($inferCode, '', 1),
            '    if sr != sample_rate:$1        from scipy.signal import resample_poly$1$2', 1)
        $staged = $m5Runtime + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
        try {
            [IO.File]::WriteAllText($staged, $lazyImport, [Text.UTF8Encoding]::new($false))
            [IO.File]::Replace($staged, $m5Runtime, [NullString]::Value)
        } finally {
            if ([IO.File]::Exists($staged)) { [IO.File]::Delete($staged) }
        }
    }
}

$layout = Join-Path $OutputDirectory 'layout.json'
if (!(Test-Path -LiteralPath $layout)) { Copy-Item -LiteralPath $layoutDefaults -Destination $layout }

foreach ($setting in 'opacity.txt', 'foreground-opacity.txt') {
    $opacity = Join-Path $OutputDirectory $setting
    if (!(Test-Path -LiteralPath $opacity)) { [IO.File]::WriteAllText($opacity, '80' + [Environment]::NewLine) }
}

$chimeVolume = Join-Path $OutputDirectory 'chime-volume.txt'
if (!(Test-Path -LiteralPath $chimeVolume)) { [IO.File]::WriteAllText($chimeVolume, '50' + [Environment]::NewLine) }

$handoffDelay = Join-Path $OutputDirectory 'handoff-delay-ms.txt'
if (!(Test-Path -LiteralPath $handoffDelay)) { [IO.File]::WriteAllText($handoffDelay, '1800' + [Environment]::NewLine) }

$stopOnRead = Join-Path $OutputDirectory 'stop-on-read.txt'
if (!(Test-Path -LiteralPath $stopOnRead)) { [IO.File]::WriteAllText($stopOnRead, '1' + [Environment]::NewLine) }

$notify = Join-Path $OutputDirectory 'notify.cjs'
Write-Output "Open $pet to launch SessionBell."
Write-Output ('notify = ' + (ConvertTo-Json -InputObject @($NodePath, $notify) -Compress))
