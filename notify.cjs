const { spawn } = require('node:child_process');
const { createHash, randomUUID } = require('node:crypto');
const { watch } = require('node:fs');
const { access, mkdir, readFile, readdir, rename, rmdir, unlink, writeFile } = require('node:fs/promises');
const { createConnection, createServer } = require('node:net');
const { homedir } = require('node:os');
const { dirname, join, normalize } = require('node:path');
const { createInterface } = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');

const queueDirectory = join(__dirname, 'queue');
const unreadDirectory = join(__dirname, 'unread');
const unreadTitlePath = join(__dirname, 'unread-title.txt');
const handledPath = join(__dirname, 'handled-turns.json');
const diagnosticsPath = join(__dirname, 'announcement-diagnostics.json');
const draftActivityPath = join(__dirname, 'draft-activity.json');
const scratchDirectory = join(__dirname, 'scratch');
const defaultIndex = join(process.env.CODEX_HOME || join(homedir(), '.codex'), 'session_index.jsonl');
const workerId = createHash('sha256').update(__dirname.toLowerCase()).digest('hex').slice(0, 24);
const workerPipe = `\\\\.\\pipe\\codex-session-voice-${workerId}`;
const threadIdPattern = /^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i;
const turnIdPattern = /^[\w-]{1,160}$/;
const recentTurnSeconds = 120;
const defaultHandoffDelayMs = 1800;
const handledRetentionMs = 5 * 60_000;
const diagnosticsLimit = 64;
const draftActivityMs = 20_000;
const queueEntryPattern = /^\d+-[a-f0-9-]+\.json$/;

const speechCommand = String.raw`
$ErrorActionPreference = 'Stop'
$script:announcementOutcome = 'skipped-before-play'

function Get-VoiceStopFade([switch]$DuringPlayback) {
    if (!$env:CODEX_VOICE_TURN) { return $null }
    if ($env:CODEX_VOICE_CHECK_PIPE) {
        $client = $null
        $reader = $null
        try {
            $client = [IO.Pipes.NamedPipeClientStream]::new('.', $env:CODEX_VOICE_CHECK_PIPE, [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
            $client.Connect(100)
            $request = if ($DuringPlayback) { [byte]1 } else { [byte]0 }
            $client.WriteByte($request)
            $reader = [IO.StreamReader]::new($client)
            $response = $reader.ReadLineAsync()
            if ($response.Wait(125)) {
                if ($response.Result -ceq 'continue') { return $null }
                if ($response.Result -match '^\d{1,4}$') {
                    $duration = [int]$response.Result
                    if ($duration -le 1000) { return $duration }
                }
            }
        } catch { }
        finally {
            if ($reader) { $reader.Dispose() }
            if ($client) { $client.Dispose() }
        }
    }
    $mode = if ($DuringPlayback) { '--should-stop' } else { '--should-skip' }
    $goalId = if ($env:CODEX_VOICE_GOAL) { $env:CODEX_VOICE_GOAL } else { '-' }
    $fade = & $env:CODEX_VOICE_NODE --no-warnings $env:CODEX_VOICE_SCRIPT $mode $env:CODEX_VOICE_INDEX $env:CODEX_VOICE_THREAD $env:CODEX_VOICE_TURN $goalId --fade
    if ($LASTEXITCODE -eq 0) { return [int]$fade }
    return $null
}

function Test-VoiceShouldSkip { return $null -ne (Get-VoiceStopFade) }

function Play-VoiceAudio($audio, $pauseName, [switch]$Stream) {
    $runtime = Join-Path $env:CODEX_VOICE_DIRECTORY 'desktop-pet\VoicePlayer.exe'
    if (Test-Path -LiteralPath $runtime) {
        $volumePath = Join-Path $env:CODEX_VOICE_DIRECTORY 'volume.txt'
        if ($pauseName) {
            if (Test-VoiceShouldSkip) { return $false }
            $stopId = [guid]::NewGuid().ToString('N')
            $stopName = 'Local\CodexVoiceSeen-' + $stopId
            $fadePath = Join-Path ([IO.Path]::GetTempPath()) ($stopId + '.fade')
            $stop = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $stopName)
            $player = $null
            try {
                $arguments = @(('"' + $audio + '"'), ('"' + $volumePath + '"'), $stopName, $pauseName, ('"' + $fadePath + '"'))
                if ($Stream) { $arguments = @('--pcm-stream') + $arguments }
                $player = Start-Process -FilePath $runtime -ArgumentList $arguments -WindowStyle Hidden -PassThru
                [void]$player.Handle
                $skip = $false
                while (!$player.WaitForExit(250)) {
                    if ($skip) { continue }
                    $fade = Get-VoiceStopFade -DuringPlayback
                    if ($null -eq $fade) { continue }
                    $skip = $true
                    try { [IO.File]::WriteAllText($fadePath, [string]$fade) } catch {}
                    [void]$stop.Set()
                }
                if ($skip -or $player.ExitCode -eq 3) { return $false }
                if ($player.ExitCode -eq 0) { return $true }
                if ($Stream) { throw 'Streaming playback failed.' }
                if ($player.ExitCode -eq 2) { throw 'The cached or synthesized recording is invalid.' }
            } finally {
                $stop.Dispose()
                if ($player) { $player.Dispose() }
                try { [IO.File]::Delete($fadePath) } catch {}
            }
        } else {
            & $runtime $audio $volumePath
            if ($LASTEXITCODE -eq 3) { return $false }
            if ($LASTEXITCODE -eq 0) { return $true }
            if ($LASTEXITCODE -eq 2) { throw 'The cached or synthesized recording is invalid.' }
        }
    }
    if ($Stream) { throw 'Streaming player is unavailable.' }
    if (Test-VoiceShouldSkip) { return $false }
    $gain = [int]$env:CODEX_VOICE_GAIN
    $adjusted = $null
    try {
        if ($gain -ne 100) {
            $ffmpeg = Join-Path $env:CODEX_VOICE_DIRECTORY 'qwen\ffmpeg.exe'
            $scaled = $false
            if (Test-Path -LiteralPath $ffmpeg) {
                $adjusted = Join-Path ([IO.Path]::GetTempPath()) ('voice-level-' + [guid]::NewGuid() + '.wav')
                $ratio = ($gain / 100).ToString([Globalization.CultureInfo]::InvariantCulture)
                $filter = "volume={0}" -f $ratio
                if ($gain -gt 100) { $filter += ',alimiter=limit=0.94:attack=5:release=50:level=0:latency=1' }
                & $ffmpeg -nostdin -hide_banner -loglevel quiet -y -i $audio -af $filter -c:a pcm_s16le $adjusted
                $scaled = $LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $adjusted)
                if ($scaled) { $audio = $adjusted }
            }
            if (!$scaled -and $gain -lt 100) { throw 'Could not apply the requested audio level.' }
        }
        $player = [System.Media.SoundPlayer]::new($audio)
        try { $player.PlaySync() }
        finally { $player.Dispose() }
        return $true
    } finally {
        if ($adjusted) { [System.IO.File]::Delete($adjusted) }
    }
}

function Play-TitledAudio($audio, [switch]$Stream) {
    $playing = Join-Path $env:CODEX_VOICE_DIRECTORY 'playing-title.txt'
    $pause = $null
    $pauseName = ''
    $published = $false
    try {
        $runtime = Join-Path $env:CODEX_VOICE_DIRECTORY 'desktop-pet\VoicePlayer.exe'
        if (Test-Path -LiteralPath $runtime) {
            $pauseName = 'Local\SessionBellPause-' + [guid]::NewGuid().ToString('N')
            $pause = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $pauseName)
        }
        $title = $env:CODEX_VOICE_TITLE
        if (!$title) { $title = 'SessionBell' }
        try {
            [IO.File]::WriteAllLines($playing, [string[]]@([string]$PID, $title, $pauseName))
            $published = $true
        } catch {}
        return (Play-VoiceAudio $audio $pauseName -Stream:$Stream)
    } finally {
        if ($published) { try { [IO.File]::Delete($playing) } catch {} }
        if ($pause) { $pause.Dispose() }
    }
}

function Read-ReplayTitle($audio) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($audio))
    try {
        $stream = $reader.BaseStream
        if ($stream.Length -lt 12 -or [Text.Encoding]::ASCII.GetString($reader.ReadBytes(4)) -cne 'RIFF') { return }
        $stream.Position = 8
        if ([Text.Encoding]::ASCII.GetString($reader.ReadBytes(4)) -cne 'WAVE') { return }
        while ($stream.Position + 8 -le $stream.Length) {
            $tag = [Text.Encoding]::ASCII.GetString($reader.ReadBytes(4))
            $size = $reader.ReadUInt32()
            if ($stream.Position + $size -gt $stream.Length) { return }
            if ($tag -ceq 'sbtl' -and $size -le 16384) {
                return [Text.Encoding]::UTF8.GetString($reader.ReadBytes([int]$size)).Trim()
            }
            $stream.Position += $size + ($size % 2)
        }
    } finally {
        $reader.Dispose()
    }
}

function Save-ReplayAudio($audio, $latest, $title) {
    $stage = $latest + '.' + [guid]::NewGuid() + '.tmp'
    $backup = $stage + '.bak'
    try {
        [IO.File]::Copy($audio, $stage)
        # A private RIFF chunk keeps the cached speech and its UTF-8 title in one file.
        $bytes = [Text.Encoding]::UTF8.GetBytes($title)
        $writer = [IO.BinaryWriter]::new([IO.File]::Open($stage, [IO.FileMode]::Open, [IO.FileAccess]::Write))
        try {
            $stream = $writer.BaseStream
            $stream.Position = $stream.Length
            if ($stream.Position % 2) { $writer.Write([byte]0) }
            $writer.Write([Text.Encoding]::ASCII.GetBytes('sbtl'))
            $writer.Write([uint32]$bytes.Length)
            $writer.Write($bytes)
            if ($bytes.Length % 2) { $writer.Write([byte]0) }
            $stream.Position = 4
            $writer.Write([uint32]($stream.Length - 8))
        } finally {
            $writer.Dispose()
        }
        if ([IO.File]::Exists($latest)) { [IO.File]::Replace($stage, $latest, $backup) }
        else { [IO.File]::Move($stage, $latest) }
    } finally {
        foreach ($path in @($stage, $backup)) { try { [IO.File]::Delete($path) } catch {} }
    }
}

function Play-Announcement($audio) {
    if (Test-VoiceShouldSkip) { return }
    if (!(Play-TitledAudio $audio)) {
        $script:announcementOutcome = 'stopped-during-playback'
        return
    }
    $script:announcementOutcome = 'played'
    if ($env:CODEX_VOICE_TEST) { return }
    $latest = Join-Path $env:CODEX_VOICE_DIRECTORY 'last-announcement.wav'
    try {
        Save-ReplayAudio $audio $latest $env:CODEX_VOICE_TITLE
    } catch {
        [Console]::Error.WriteLine('Could not save the last voice announcement.')
    }
}

function Try-StreamAnnouncement {
    $folder = $env:CODEX_VOICE_STREAM
    if (!$folder) { return $false }
    $pcm = Join-Path $folder 'speech.pcm'
    $done = Join-Path $folder 'done'
    $failed = Join-Path $folder 'failed'
    $chimeVolume = 50
    try {
        $chime = [IO.File]::ReadAllText((Join-Path $env:CODEX_VOICE_DIRECTORY 'chime-volume.txt')).Trim()
        $parsed = 0
        if ([int]::TryParse($chime, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed) -and $parsed -le 200) {
            $chimeVolume = $parsed
        }
    } catch { }
    # The enabled chime gives the synthesizer another 210 ms before speech starts.
    $minimumBuffer = if ($chimeVolume -gt 0) { 11520 } else { 19200 }
    $bufferWait = [Diagnostics.Stopwatch]::StartNew()
    $waiting = $false
    while ($bufferWait.ElapsedMilliseconds -lt 2500) {
        if (Test-Path -LiteralPath $failed) { return $false }
        $audio = Get-Item -LiteralPath $pcm -ErrorAction SilentlyContinue
        if ($audio -and ($audio.Length -ge $minimumBuffer -or (Test-Path -LiteralPath $done))) {
            try {
                $env:CODEX_VOICE_STREAM_CHIME = $chimeVolume.ToString([Globalization.CultureInfo]::InvariantCulture)
                if (!(Play-TitledAudio $pcm -Stream)) {
                    $script:announcementOutcome = 'stopped-during-playback'
                    return $true
                }
                $script:announcementOutcome = 'played-stream'
                $latest = Join-Path $env:CODEX_VOICE_DIRECTORY 'last-announcement.wav'
                Save-ReplayAudio (Join-Path $folder 'speech.wav') $latest $env:CODEX_VOICE_TITLE
            } catch {
                # Once playback may have started, never play the whole announcement again.
                if ($script:announcementOutcome -ne 'played-stream') { $script:announcementOutcome = 'stream-interrupted' }
                else { [Console]::Error.WriteLine('Could not save the last voice announcement.') }
            }
            return $true
        }
        if (!$waiting) {
            if (Test-VoiceShouldSkip) { return $true }
            $waiting = $true
        }
        Start-Sleep -Milliseconds 20
    }
    [IO.File]::WriteAllText((Join-Path $folder 'cancel'), '')
    return $false
}

function Invoke-NeuralSpeech($engineDirectory, $modelRelativePath) {
    $python = Join-Path $engineDirectory 'venv\Scripts\python.exe'
    $script = Join-Path $engineDirectory 'speak.py'
    $model = Join-Path $engineDirectory $modelRelativePath
    if (!(Test-Path -LiteralPath $python) -or !(Test-Path -LiteralPath $script) -or !(Test-Path -LiteralPath $model)) {
        return $false
    }

    $audio = Join-Path ([System.IO.Path]::GetTempPath()) ("codex-voice-" + [guid]::NewGuid() + '.wav')
    $stdout = $audio + '.out'
    $stderr = $audio + '.err'
    $synthesis = $null
    try {
        $synthesis = Start-Process -FilePath $python -ArgumentList @(('"' + $script + '"'), ('"' + $audio + '"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        # Retain the process handle so Windows PowerShell can read the exit code after it exits.
        [void]$synthesis.Handle
        if (!$synthesis.WaitForExit(135000)) {
            Stop-Process -InputObject $synthesis -ErrorAction SilentlyContinue
            [void]$synthesis.WaitForExit(5000)
            if ($env:CODEX_VOICE_TEST) { [Console]::Error.WriteLine('Local voice synthesis timed out.') }
            return $false
        }
        if ($env:CODEX_VOICE_TEST) {
            Get-Content -LiteralPath $stderr,$stdout -Tail 16 -ErrorAction SilentlyContinue |
                ForEach-Object { [Console]::Error.WriteLine([string]$_) }
        }
        if ($synthesis.ExitCode -ne 0 -or !(Test-Path -LiteralPath $audio -PathType Leaf)) { return $false }
        Play-Announcement $audio
        return $true
    } catch {
        if ($env:CODEX_VOICE_TEST) { [Console]::Error.WriteLine($_.Exception.Message) }
        return $false
    } finally {
        if ($synthesis) { $synthesis.Dispose() }
        foreach ($path in @($audio,$stdout,$stderr)) { try { [IO.File]::Delete($path) } catch {} }
    }
}

$mutex = [System.Threading.Mutex]::new($false, 'Local\CodexSessionVoice')
$ownsMutex = $false
try {
    try { $ownsMutex = $mutex.WaitOne() }
    catch [System.Threading.AbandonedMutexException] { $ownsMutex = $true }
    if ($env:CODEX_VOICE_REPLAY -eq '1') {
        $latest = Join-Path $env:CODEX_VOICE_DIRECTORY 'last-announcement.wav'
        if (!(Test-Path -LiteralPath $latest)) { exit 3 }
        $titlePath = Join-Path $env:CODEX_VOICE_DIRECTORY 'last-announcement-title.txt'
        try { $env:CODEX_VOICE_TITLE = Read-ReplayTitle $latest } catch {}
        if (!$env:CODEX_VOICE_TITLE) {
            try { $env:CODEX_VOICE_TITLE = [IO.File]::ReadAllText($titlePath).Trim() } catch {}
        }
        [void](Play-TitledAudio $latest)
        return
    }
    if (Try-StreamAnnouncement) { return }
    if (Test-VoiceShouldSkip) { return }
    $preferredDirectory = Join-Path $env:CODEX_VOICE_DIRECTORY 'model-auditions'
    if ($env:CODEX_VOICE_ENGINE -eq 'FireRedTTS3') {
        $preferredModel = 'models\FireRedTTS3-Instruct-GGUF\fireredtts3-instruct-q8_0.gguf'
    } else {
        $preferredModel = 'models\M5-TTS-50M-ONNX\.ready'
    }
    if (Invoke-NeuralSpeech $preferredDirectory $preferredModel) {
        if ($env:CODEX_VOICE_TEST) { [Console]::WriteLine('Engine: ' + $env:CODEX_VOICE_ENGINE) }
        return
    }
    $qwen = Join-Path $env:CODEX_VOICE_DIRECTORY 'qwen'
    if (Invoke-NeuralSpeech $qwen 'models\qwen-talker-1.7b-customvoice-Q4_K_M.gguf') {
        if ($env:CODEX_VOICE_TEST) { [Console]::WriteLine('Engine: Qwen3-TTS') }
        return
    }
    $kokoro = Join-Path $env:CODEX_VOICE_DIRECTORY 'kokoro'
    if (Invoke-NeuralSpeech $kokoro 'kokoro-int8-multi-lang-v1_1\tokens.txt') {
        if ($env:CODEX_VOICE_TEST) { [Console]::WriteLine('Engine: Kokoro') }
        return
    }
    if ($env:CODEX_VOICE_TEST) { [Console]::WriteLine('Engine: Windows Speech') }
    Add-Type -AssemblyName System.Speech
    $speaker = [System.Speech.Synthesis.SpeechSynthesizer]::new()
    try {
        $chineseVoice = $speaker.GetInstalledVoices() | Where-Object {
            $_.Enabled -and $_.VoiceInfo.Culture.Name -eq 'zh-CN'
        } | Select-Object -First 1
        if ($chineseVoice) { $speaker.SelectVoice($chineseVoice.VoiceInfo.Name) }
        $audio = Join-Path ([IO.Path]::GetTempPath()) ('voice-fallback-' + [guid]::NewGuid() + '.wav')
        try {
            $speaker.SetOutputToWaveFile($audio)
            $speaker.Speak($env:CODEX_VOICE_SENTENCE)
            $speaker.SetOutputToNull()
            Play-Announcement $audio
        } catch {
            if (Test-VoiceShouldSkip) { return }
            $speaker.SetOutputToDefaultAudioDevice()
            $speaker.Volume = [Math]::Min(100, [int]$env:CODEX_VOICE_GAIN)
            $speaker.Speak($env:CODEX_VOICE_SENTENCE)
            $script:announcementOutcome = 'played'
        } finally {
            $speaker.SetOutputToNull()
            [IO.File]::Delete($audio)
        }
    } finally { $speaker.Dispose() }
} finally {
    if ($ownsMutex) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
    if ($env:CODEX_VOICE_TURN -and !$env:CODEX_VOICE_TEST) {
        [Console]::WriteLine('SessionBellOutcome=' + $script:announcementOutcome)
    }
}
`;

function cleanTitle(value) {
    return typeof value === 'string' ? value.replace(/[\p{Cc}\p{Cf}\s]+/gu, ' ').trim() : '';
}

function readSpokenSummary(message) {
    if (typeof message !== 'string') return '';
    const lines = [];
    let fence = '';
    for (const rawLine of message.split(/\r?\n/)) {
        const line = rawLine.trim();
        const marker = /^(`{3,}|~{3,})/.exec(line)?.[0];
        if (fence) {
            if (marker?.startsWith(fence) && marker === line) fence = '';
        } else if (marker) {
            fence = marker;
        } else if (line) {
            lines.push(line);
        }
    }
    const marked = lines.map(line => /^<!--[ \t]*语音摘要[：:][ \t]*(.+?)[ \t]*-->$/.exec(line)?.[1])
        .filter(Boolean).at(-1);
    const paragraph = lines.find(line => !/^(?:[#>|<]|[-*+] |\d+[.)] )/.test(line)) || marked;
    if (!paragraph) return '';

    const text = cleanTitle(paragraph.replace(/\[([^\]]+)\]\([^)]*\)/g, '$1').replace(/[`*_]/g, ''));
    const protectedPeriods = new Set(Array.from(
        text.matchAll(/\b(?:(?:[A-Za-z]\.){2,}|(?:Mr|Mrs|Ms|Dr|Prof|Sr|Jr|vs)\.)/gi),
        match => match.index + match[0].length - 1,
    ));
    let content = text;
    for (const end of text.matchAll(/[。！？]+[”’」』"]*|[.!?]+[”’」』"]*(?=\s|$|\p{Script=Han})/gu)) {
        if (end[0] === '.' && protectedPeriods.has(end.index)) continue;
        content = text.slice(0, end.index) + end[0].replace(/^[。！？.!?]+/u, '');
        break;
    }
    return content && [...content].length <= 110 ? `${content}。` : '';
}

async function readIndexedTitle(indexPath, threadId) {
    const contents = await readFile(indexPath, 'utf8').catch(() => '');
    const lines = contents.split('\n');
    for (let index = lines.length - 1; index >= 0; index--) {
        if (!lines[index].includes(threadId)) continue;
        let row;
        try { row = JSON.parse(lines[index]); }
        catch { continue; }
        if (row?.id === threadId) return cleanTitle(row.thread_name);
    }
    return '';
}

function latestDatabase(entries, prefix) {
    const pattern = new RegExp(`^${prefix}_(\\d+)\\.sqlite$`);
    const versions = entries.map(name => pattern.exec(name)).filter(Boolean);
    versions.sort((a, b) => Number(b[1]) - Number(a[1]));
    return versions[0]?.[0];
}

async function findTitle(indexPath, threadId, retries = 24) {
    const indexed = await readIndexedTitle(indexPath, threadId);
    if (indexed) return indexed;

    const stateDirectory = dirname(indexPath);
    const entries = await readdir(stateDirectory).catch(() => []);
    const stateFile = latestDatabase(entries, 'state');
    const statePath = stateFile ? join(stateDirectory, stateFile) : null;
    for (let attempt = 0; attempt <= retries; attempt++) {
        if (statePath) {
            // `name` is the session name. `title` can contain the first prompt.
            try {
                const { DatabaseSync } = require('node:sqlite');
                const state = new DatabaseSync(statePath, { readOnly: true, timeout: 350 });
                try {
                    const name = cleanTitle(state.prepare('SELECT name FROM threads WHERE id = ?').get(threadId)?.name);
                    if (name) return name;
                } finally { state.close(); }
            } catch { /* The index is still available while the database is busy or being upgraded. */ }
        }
        if (attempt === retries) break;
        await delay(500);
        const name = await readIndexedTitle(indexPath, threadId);
        if (name) return name;
    }
    return '';
}

async function hasReadTurn(indexPath, threadId, turnId) {
    if (!indexPath || !threadIdPattern.test(threadId || '') || !turnIdPattern.test(turnId || '')) return false;
    try {
        const directory = dirname(indexPath);
        const entries = await readdir(directory);
        const stateFile = latestDatabase(entries, 'state');
        if (!stateFile) return false;
        const { DatabaseSync } = require('node:sqlite');
        const state = new DatabaseSync(join(directory, stateFile), { readOnly: true, timeout: 350 });
        let receipt;
        try {
            receipt = state.prepare('SELECT first_unread_turn, last_published_turn FROM thread_read_receipts WHERE thread_id = ?').get(threadId);
        } finally { state.close(); }
        if (!receipt?.last_published_turn) return false;
        if (receipt.last_published_turn === turnId) return receipt.first_unread_turn === null;
        if (receipt.first_unread_turn === turnId) return false;

        const boundary = receipt.first_unread_turn ?? receipt.last_published_turn;
        const historyFile = latestDatabase(entries, 'thread_history');
        if (!historyFile) return false;
        const history = new DatabaseSync(join(directory, historyFile), { readOnly: true, timeout: 350 });
        try {
            const target = historyTurn(history, threadId, turnId);
            const seenThrough = historyTurn(history, threadId, boundary);
            if (!target || !seenThrough) return false;
            if (target.threadId === seenThrough.threadId) return target.ordinal < seenThrough.ordinal;
            // Ordinals belong to one history projection. Compare terminal timestamps across projections.
            return Number.isFinite(target.finishedAt) && target.finishedAt > 0
                && Number.isFinite(seenThrough.finishedAt) && target.finishedAt < seenThrough.finishedAt;
        } finally { history.close(); }
    } catch { return undefined; }
}

function historyTurn(history, threadId, turnId) {
    const columns = 'thread_id AS threadId, turn_id AS id, rollout_ordinal AS ordinal, status, completed_at AS finishedAt';
    const direct = history.prepare(`SELECT ${columns} FROM thread_turns WHERE thread_id = ? AND turn_id = ?`)
        .get(threadId, turnId);
    if (direct || !threadIdPattern.test(turnId)) return direct;
    const matches = history.prepare(`SELECT ${columns} FROM thread_turns WHERE turn_id = ? LIMIT 2`).all(turnId);
    return matches.length === 1 ? matches[0] : undefined;
}

async function openCodexDatabase(indexPath, prefix) {
    const directory = dirname(indexPath);
    const database = latestDatabase(await readdir(directory), prefix);
    if (!database) return null;
    const { DatabaseSync } = require('node:sqlite');
    return new DatabaseSync(join(directory, database), { readOnly: true, timeout: 350 });
}

async function notificationVisibility(indexPath, threadId) {
    try {
        const state = await openCodexDatabase(indexPath, 'state');
        if (!state) return 'unknown';
        try {
            const thread = state.prepare('SELECT archived, attached_thread_parent_id AS parent FROM threads WHERE id = ?')
                .get(threadId);
            if (!thread) return 'unknown';
            return thread.archived || thread.parent !== null ? 'hidden' : 'standalone';
        } catch (error) {
            // A pre-attachment schema can still identify its own standalone threads.
            if (!/^no such column: attached_thread_parent_id\b/.test(error.message)) throw error;
            const thread = state.prepare('SELECT archived FROM threads WHERE id = ?').get(threadId);
            if (!thread) return 'unknown';
            return thread.archived ? 'hidden' : 'standalone';
        } finally { state.close(); }
    } catch {
        return 'unknown';
    }
}

async function readGoal(indexPath, threadId) {
    const goals = await openCodexDatabase(indexPath, 'goals');
    if (!goals) return null;
    try {
        return goals.prepare('SELECT goal_id AS id, status FROM thread_goals WHERE thread_id = ?').get(threadId);
    } finally { goals.close(); }
}

function notificationKey({ indexPath, threadId, turnId }) {
    if (!turnId) return null;
    const address = `${normalize(indexPath).toLowerCase()}\0${threadId.toLowerCase()}\0${turnId}`;
    return createHash('sha256').update(address).digest('hex');
}

async function loadHandledTurns() {
    const cutoff = Date.now() - handledRetentionMs;
    try {
        const entries = JSON.parse(await readFile(handledPath, 'utf8'));
        return new Map(entries.filter(entry => Array.isArray(entry) && /^[a-f0-9]{64}$/.test(entry[0])
            && Number.isFinite(entry[1]) && entry[1] >= cutoff));
    } catch {
        // Older installations only stored unread titles. Recover their recent notifications once.
        const handled = new Map();
        const files = await readdir(unreadDirectory).catch(() => []);
        for (const filename of files.filter(name => /^\d+-[a-f0-9-]+\.json$/.test(name))) {
            const time = Number(filename.split('-', 1)[0]);
            if (time < cutoff) continue;
            try {
                const entry = JSON.parse(await readFile(join(unreadDirectory, filename), 'utf8'));
                if (typeof entry.indexPath === 'string' && threadIdPattern.test(entry.threadId ?? '')
                    && turnIdPattern.test(entry.turnId ?? '')) handled.set(notificationKey(entry), time);
            } catch { /* A damaged title cannot prevent the worker from starting. */ }
        }
        await writeAtomically(handledPath, JSON.stringify([...handled])).catch(() => {});
        return handled;
    }
}

function hasReplyRequest(message) {
    return typeof message === 'string' && message.trim().split(/\r?\n/u).slice(-4)
        .some(line => !/^\s*(?:>|#|`)/u.test(line) && requestsReply(line));
}

function requestsReply(summary) {
    return /(?:(?:需要|等待)(?:你|您)(?:先)?|请(?:你|您)?(?:先)?)(?:回复|答复|确认|选择|提供|批准|授权)|\b(?:need (?:you|your) (?:to (?:reply|answer|confirm|choose|provide|approve)|input|confirmation)|waiting for your (?:reply|answer|confirmation)|please (?:reply|answer|confirm|choose|approve))\b/iu.test(summary || '');
}

async function workState(indexPath, threadId, turnId) {
    const busy = { unfinished: true };
    if (!indexPath || !threadIdPattern.test(threadId || '')) return busy;
    try {
        const directory = dirname(indexPath);
        const entries = await readdir(directory);
        const queueFile = latestDatabase(entries, 'queue');
        const historyFile = latestDatabase(entries, 'thread_history');
        const { DatabaseSync } = require('node:sqlite');
        let storageThread = threadId;
        if (historyFile && turnIdPattern.test(turnId || '')) {
            const history = new DatabaseSync(join(directory, historyFile), { readOnly: true, timeout: 350 });
            try {
                const finished = historyTurn(history, threadId, turnId);
                if (finished) {
                    storageThread = finished.threadId;
                    if (finished.status === 'inProgress') return busy;
                    // A new root turn or a running continuation supersedes the reported result.
                    const newer = history.prepare(`
                        SELECT 1 FROM thread_turns
                        WHERE thread_id = ? AND rollout_ordinal > ?
                            AND (status = 'inProgress' OR root_turn_id IS NULL OR root_turn_id = turn_id OR first_user_item_id IS NOT NULL)
                        LIMIT 1
                    `).get(storageThread, finished.ordinal);
                    if (newer) return busy;
                }
            } finally { history.close(); }
        }

        let revision = '';
        if (queueFile) {
            const queue = new DatabaseSync(join(directory, queueFile), { readOnly: true, timeout: 350 });
            try {
                queue.exec('BEGIN');
                if (queue.prepare('SELECT 1 FROM queued_items WHERE thread_id IN (?, ?) LIMIT 1').get(threadId, storageThread))
                    return busy;
                if (queue.prepare("SELECT 1 FROM sqlite_master WHERE name = 'queued_thread_revisions' AND type = 'table'").get()) {
                    revision = queue.prepare(`
                        SELECT revision FROM queued_thread_revisions WHERE thread_id IN (?, ?) ORDER BY thread_id
                    `).all(threadId, storageThread).map(row => row.revision).join(',');
                }
            } finally { queue.close(); }
        }
        return { unfinished: false, revision };
    } catch {
        // A present but unreadable work queue is not evidence that the thread is idle.
        return { unfinished: true, unavailable: true };
    }
}

async function readStopFade() {
    const setting = (await readFile(join(__dirname, 'read-stop.txt'), 'utf8').catch(() => '')).trim();
    if (setting === 'continue') return null;
    if (['0', '500', '1000'].includes(setting)) return Number(setting);
    const legacy = (await readFile(join(__dirname, 'stop-on-read.txt'), 'utf8').catch(() => '')).trim();
    return legacy === '0' ? null : 500;
}

function draftText(value) {
    if (typeof value === 'string') return value;
    if (!value || typeof value !== 'object') return '';
    if (typeof value.text === 'string') return value.text;
    if (Array.isArray(value.content)) return value.content.map(draftText).join('\n');
    return draftText(value.document);
}

function codexDraftSignatures(indexPath) {
    const { DatabaseSync } = require('node:sqlite');
    const db = new DatabaseSync(join(dirname(indexPath), '.codex-global-state.sqlite'), {
        readOnly: true, timeout: 80,
    });
    try {
        const signatures = new Map();
        const rows = db.prepare(
            "SELECT value FROM settings WHERE scope = 'atom' " +
            "AND key IN ('composer-prompt-drafts-v2', 'composer-retained-documents-v1') " +
            "AND length(value) <= 1048576 ORDER BY key DESC"
        ).all();
        for (const row of rows) {
            const drafts = JSON.parse(row.value);
            if (!drafts || typeof drafts !== 'object' || Array.isArray(drafts)) return null;
            for (const [key, record] of Object.entries(drafts)) {
                if (!key.startsWith('local:')) continue;
                const threadId = key.slice(6).toLowerCase();
                if (!threadIdPattern.test(threadId)) continue;
                const draft = record?.draft ?? record;
                const content = draftText(typeof draft === 'string' ? draft : (draft?.prompt ?? draft?.document));
                if (!content.trim()) continue;
                signatures.set(threadId, createHash('sha256').update(content).digest('hex'));
            }
        }
        return signatures;
    } finally { db.close(); }
}

async function watchDraftActivity(indexPath) {
    let previous;
    const active = new Map();
    let written = '';
    for (;;) {
        const now = Date.now();
        try {
            const next = codexDraftSignatures(indexPath);
            if (next) {
                if (previous) {
                    for (const [id, signature] of next)
                        if (previous.get(id) !== signature) active.set(id, now + draftActivityMs);
                    for (const id of active.keys())
                        if (!next.has(id)) active.delete(id);
                }
                previous = next;
            }
        } catch { /* Unsupported or temporarily unavailable Codex metadata. */ }
        for (const [id, expiry] of active)
            if (expiry <= now) active.delete(id);
        const snapshot = JSON.stringify(Object.fromEntries(active));
        if (snapshot !== written) {
            try {
                await writeAtomically(draftActivityPath, snapshot);
                written = snapshot;
            } catch { /* Retry the next observation. */ }
        }
        await delay(350);
    }
}

async function isComposing(indexPath, threadId) {
    if (!indexPath || normalize(indexPath).toLowerCase() !== normalize(defaultIndex).toLowerCase() ||
        !threadIdPattern.test(threadId || '')) return false;
    try {
        const active = JSON.parse(await readFile(draftActivityPath, 'utf8'));
        const expires = active?.[threadId.toLowerCase()];
        const now = Date.now();
        return Number.isFinite(expires) && expires > now && expires <= now + draftActivityMs;
    } catch { return false; }
}

async function announcementStopFade(indexPath, threadId, turnId, duringPlayback, blockedGoalId) {
    const visibility = await notificationVisibility(indexPath, threadId);
    if (visibility === 'hidden' || (!duringPlayback && visibility === 'unknown')) return 12;
    const work = await workState(indexPath, threadId, turnId);
    if (work.unfinished && !(duringPlayback && work.unavailable)) return 12;
    if (await isComposing(indexPath, threadId)) return duringPlayback ? 80 : 0;
    if (blockedGoalId && blockedGoalId !== '-') {
        try {
            const goal = await readGoal(indexPath, threadId);
            if (goal?.id !== blockedGoalId || goal.status !== 'blocked') return 12;
        } catch {
            if (!duringPlayback) return 12;
        }
    }
    const read = await hasReadTurn(indexPath, threadId, turnId);
    if (duringPlayback) return read === true ? readStopFade() : null;
    return read === true || read === undefined ? 0 : null;
}

function run(executable, args, options) {
    return new Promise((resolve, reject) => {
        const child = spawn(executable, args, options);
        let stdout = '';
        if (child.stdout) {
            child.stdout.setEncoding('utf8');
            child.stdout.on('data', chunk => { stdout = (stdout + chunk).slice(-4096); });
        }
        child.once('error', reject);
        child.once('close', (code, signal) => {
            if (code === 0) resolve(stdout);
            else reject(new Error(`Child process failed (${code ?? signal})`));
        });
    });
}

async function readVolume() {
    const volumeText = (await readFile(join(__dirname, 'volume.txt'), 'utf8').catch(() => '')).trim();
    return /^\d{1,3}$/.test(volumeText) && Number(volumeText) <= 200 ? Number(volumeText) : 100;
}

async function readHandoffDelay() {
    const setting = (await readFile(join(__dirname, 'handoff-delay-ms.txt'), 'utf8').catch(() => '')).trim();
    const milliseconds = Number(setting);
    return /^\d+$/.test(setting) && milliseconds <= 2_147_483_647 ? milliseconds : defaultHandoffDelayMs;
}

function createM5Streamer() {
    const root = join(__dirname, 'model-auditions');
    const python = join(root, 'venv', 'Scripts', 'python.exe');
    const script = join(root, 'm5_stream.py');
    let child;
    let ready = false;
    let starting = false;
    let retryAt = 0;
    let checkEngineAt = 0;
    let suspended;
    let active;

    async function clean(request) {
        if (!request?.released || !request.finished) return;
        for (const name of ['speech.pcm', 'speech.wav', 'done', 'failed', 'cancel'])
            await unlink(join(request.path, name)).catch(() => {});
        await rmdir(request.path).catch(() => {});
    }

    function finish(request) {
        if (!request || request.finished) return;
        clearTimeout(request.timeout);
        request.finished = true;
        if (active === request) active = undefined;
        void clean(request);
    }

    async function warm() {
        if (starting || Date.now() < checkEngineAt || process.platform !== 'win32') return;
        checkEngineAt = Date.now() + 2000;
        starting = true;
        try {
            const engine = (await readFile(join(__dirname, 'engine.txt'), 'utf8').catch(() => '')).trim();
            if (engine === 'FireRedTTS3') {
                if (child && !active) {
                    suspended = child;
                    child.kill();
                }
                return;
            }
            if (child || Date.now() < retryAt) return;
            await Promise.all([python, script, join(root, 'models', 'M5-TTS-50M-ONNX', '.ready'),
                join(__dirname, 'desktop-pet', 'VoicePlayer.exe')].map(path => access(path)));
            await mkdir(scratchDirectory, { recursive: true });
            const processRef = spawn(python, ['-u', script, scratchDirectory], {
                stdio: ['pipe', 'pipe', 'ignore'], windowsHide: true, cwd: root,
                env: { ...process.env, PYTHONUTF8: '1', PYTHONDONTWRITEBYTECODE: '1',
                    TEMP: scratchDirectory, TMP: scratchDirectory, TMPDIR: scratchDirectory },
            });
            child = processRef;
            const boot = setTimeout(() => processRef.kill(), 30_000);
            const lines = createInterface({ input: processRef.stdout });
            lines.on('line', line => {
                if (child !== processRef) return;
                if (line === 'ready') {
                    clearTimeout(boot);
                    ready = true;
                } else if (active?.id === line) finish(active);
            });
            processRef.stdin.on('error', () => processRef.kill());
            processRef.once('error', () => processRef.kill());
            processRef.once('close', async () => {
                clearTimeout(boot);
                lines.close();
                ready = false;
                const request = active;
                if (request) {
                    await writeFile(join(request.path, 'failed'), '').catch(() => {});
                    finish(request);
                }
                child = undefined;
                retryAt = suspended === processRef ? 0 : Date.now() + 30_000;
                suspended = undefined;
            });
        } catch {
            retryAt = Date.now() + 30_000;
        } finally {
            starting = false;
        }
    }

    return {
        warm,
        async submit(text) {
            if (!ready || active || text.length > 500) return;
            const processRef = child;
            const id = 'm5-' + randomUUID();
            const request = { id, path: join(scratchDirectory, id), text };
            await mkdir(request.path);
            if (!ready || child !== processRef) {
                await rmdir(request.path).catch(() => {});
                return;
            }
            active = request;
            request.timeout = setTimeout(() => processRef.kill(), 25_000);
            processRef.stdin.write(JSON.stringify({ id, text }) + '\n', 'utf8');
            return request;
        },
        async release(request) {
            if (!request || request.released) return;
            if (!request.finished) await writeFile(join(request.path, 'cancel'), '').catch(() => {});
            request.released = true;
            await clean(request);
        },
    };
}

async function openPlaybackCheck(options) {
    if (process.platform !== 'win32' || !options.CODEX_VOICE_TURN) return;
    const name = 'sessionbell-check-' + randomUUID();
    const server = createServer(socket => {
        socket.on('error', () => {});
        socket.setTimeout(500, () => socket.destroy());
        socket.once('data', async bytes => {
            if (bytes.length !== 1 || bytes[0] > 1) {
                socket.destroy();
                return;
            }
            try {
                const fade = await announcementStopFade(options.CODEX_VOICE_INDEX, options.CODEX_VOICE_THREAD,
                    options.CODEX_VOICE_TURN, bytes[0] === 1, options.CODEX_VOICE_GOAL);
                socket.end((fade === null ? 'continue' : String(fade)) + '\n');
            } catch {
                socket.destroy();
            }
        });
    });
    try {
        await new Promise((resolve, reject) => {
            server.once('error', reject);
            server.listen('\\\\.\\pipe\\' + name, resolve);
        });
    } catch { return; }
    return { name, server };
}

async function playSpeech(volume, options, test = false) {
    await mkdir(scratchDirectory, { recursive: true });
    const scriptPath = join(scratchDirectory, `speech-${randomUUID()}.ps1`);
    await writeFile(scriptPath, '\uFEFF' + speechCommand, { flag: 'wx' });
    let check;
    try {
        check = await openPlaybackCheck(options);
        return await run(join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe'), [
            '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', scriptPath,
        ], {
            stdio: test ? 'inherit' : options.CODEX_VOICE_TURN ? ['ignore', 'pipe', 'ignore'] : 'ignore',
            windowsHide: true,
            env: {
                ...process.env,
                TEMP: scratchDirectory,
                TMP: scratchDirectory,
                TMPDIR: scratchDirectory,
                CODEX_VOICE_DIRECTORY: __dirname,
                CODEX_VOICE_TEST: test ? '1' : '',
                CODEX_VOICE_VOLUME: '100',
                CODEX_VOICE_GAIN: String(volume),
                CODEX_VOICE_REPLAY: '',
                CODEX_VOICE_TITLE: '',
                CODEX_VOICE_TURN: '',
                CODEX_VOICE_GOAL: '',
                CODEX_VOICE_STREAM: '',
                CODEX_VOICE_STREAM_CHIME: '',
                ...options,
                CODEX_VOICE_CHECK_PIPE: check?.name ?? '',
            },
        });
    } finally {
        check?.server.close();
        await unlink(scriptPath).catch(() => {});
    }
}

async function speak({ indexPath, threadId, turnId, summary, blockedGoalId, needsReply }, mode, handled, handoff, streamer) {
    const test = mode === '--preview' || mode === '--speak-test';
    let volume;
    if (mode === '--speak-test') {
        volume = await readVolume();
        process.stdout.write(`Volume: ${volume}\n`);
        if (volume === 0) return;
    }

    const index = indexPath || defaultIndex;
    const key = notificationKey({ indexPath: index, threadId, turnId });
    if (!test && key && handled?.has(key)) return 'duplicate';
    if (!test && await isComposing(index, threadId)) return { outcome: 'editing-draft', handled: true };
    let revision;
    if (!test) {
        if (handoff?.readyAt > performance.now()) return 'waiting';
        const visibility = await notificationVisibility(index, threadId);
        if (visibility === 'unknown') return 'retry';
        if (visibility === 'hidden') return 'hidden-session';
        const initial = await workState(index, threadId, turnId);
        const initiallyRead = await hasReadTurn(index, threadId, turnId);
        if (initial.unavailable || initiallyRead === undefined) return 'retry';
        if (initiallyRead) return 'already-read';
        if (initial.unfinished) return 'session-still-working';
        // Give Codex time to publish queue changes without holding up other sessions.
        revision = handoff?.revision ?? initial.revision;
        if (handoff && handoff.readyAt === undefined) {
            handoff.revision = revision;
            const milliseconds = await readHandoffDelay();
            handoff.readyAt = performance.now() + milliseconds;
        }
        if (!handoff) {
            const milliseconds = await readHandoffDelay();
            if (milliseconds > 0) await delay(milliseconds);
        }
        if (initial.revision !== revision) return 'queue-changed';
        let goal;
        try { goal = await readGoal(index, threadId); }
        catch { return 'retry'; }
        if (blockedGoalId) {
            if (goal?.id !== blockedGoalId || goal.status !== 'blocked') return 'goal-no-longer-blocked';
        } else if (goal?.status === 'active' || goal?.status === 'paused' || goal?.status === 'blocked') {
            const summaryAsks = requestsReply(summary);
            if (!needsReply && !summaryAsks) return 'goal-still-running';
            if (goal.status === 'blocked') blockedGoalId = goal.id;
            if (!summaryAsks) summary = `${summary ? summary + ' ' : ''}需要你回复后才能继续。`;
        }
    }
    const indexedTitle = await findTitle(index, threadId.toLowerCase(), handoff ? 0 : undefined);
    if (!indexedTitle) return handoff ? 'retry' : undefined;
    const title = indexedTitle.replace(/^\[[^\[\]]+\]\s*/, '') || indexedTitle;
    if (!test) {
        const visibility = await notificationVisibility(index, threadId);
        if (visibility === 'hidden') return 'hidden-session';
        if (visibility === 'unknown') return 'retry';
        const work = await workState(index, threadId, turnId);
        const read = await hasReadTurn(index, threadId, turnId);
        if (work.unavailable || read === undefined) return 'retry';
        if (read) return 'already-read';
        if (work.unfinished) return 'session-still-working';
        if (work.revision !== revision) return 'queue-changed';
    }
    const sentence = `${title.replace(/[。！？.!?]+$/u, '')}。${cleanTitle(summary) || '本轮结束。'}`;
    volume ??= await readVolume();
    const engineSetting = (await readFile(join(__dirname, 'engine.txt'), 'utf8').catch(() => '')).trim();
    const engine = engineSetting === 'FireRedTTS3' ? 'FireRedTTS3' : 'M5-TTS';
    if (!test && volume > 0 && engine === 'M5-TTS' && handoff && streamer) {
        if (handoff.stream && handoff.stream.text !== sentence) {
            await streamer.release(handoff.stream);
            handoff.stream = undefined;
        }
        handoff.stream ??= await streamer.submit(sentence).catch(() => undefined);
    }
    if (!test && handoff?.readyAt > performance.now()) return 'waiting';
    if (!test && turnIdPattern.test(turnId || '')) {
        await saveUnreadTitle({ indexPath: index, threadId, turnId, title, blockedGoalId }).catch(() => {
            process.stderr.write('Could not save the unread Codex session title.\n');
        });
    }
    if (!test && volume === 0) return { outcome: 'muted', handled: true };
    const requestedStyle = (await readFile(join(__dirname, 'style.txt'), 'utf8').catch(() => '')).trim();
    const style = ['温柔', '轻快', '沉稳'].includes(requestedStyle) ? requestedStyle : '温柔';
    if (test) process.stdout.write(`${sentence}\n`);
    if (mode === '--preview') return;

    const stdout = await playSpeech(volume, {
        CODEX_VOICE_ENGINE: engine,
        CODEX_VOICE_SENTENCE: sentence,
        CODEX_VOICE_TITLE: title,
        CODEX_VOICE_STYLE: style,
        CODEX_VOICE_STREAM: engine === 'M5-TTS' ? (handoff?.stream?.path ?? '') : '',
        ...(!test ? {
            CODEX_VOICE_NODE: process.execPath,
            CODEX_VOICE_SCRIPT: __filename,
            CODEX_VOICE_INDEX: index,
            CODEX_VOICE_THREAD: threadId,
            CODEX_VOICE_TURN: turnId || '-',
            CODEX_VOICE_GOAL: blockedGoalId || '',
        } : {}),
    }, test);
    if (!test) {
        const result = /^SessionBellOutcome=(played|played-stream|skipped-before-play|stopped-during-playback|stream-interrupted)\s*$/m.exec(stdout);
        return { outcome: result?.[1] || 'playback-outcome-unavailable', handled: true };
    }
}

function workerState() {
    return new Promise(resolve => {
        const socket = createConnection(workerPipe);
        let connected = false;
        const finish = state => { socket.destroy(); resolve(state); };
        socket.once('connect', () => { connected = true; });
        socket.once('data', data => finish(data.toString() === 'ready' ? 'ready' : 'waiting'));
        socket.once('end', () => finish(connected ? 'waiting' : 'stopped'));
        socket.once('error', () => finish(connected ? 'waiting' : 'stopped'));
        socket.setTimeout(250, () => finish(connected ? 'waiting' : 'stopped'));
    });
}

async function startWorker() {
    if (await workerState() !== 'stopped') return;
    let startError;
    const worker = spawn(process.execPath, ['--no-warnings', __filename, '--worker'], {
        detached: true, stdio: 'ignore', windowsHide: true, cwd: __dirname,
    });
    worker.once('error', error => { startError = error; });
    worker.unref();
    for (let attempt = 0; attempt < 20; attempt++) {
        if (startError) throw startError;
        if (await workerState() !== 'stopped') return;
        await delay(100);
    }
    throw new Error('Voice worker did not start.');
}

async function writeAtomically(path, contents) {
    const temporary = `${path}.${randomUUID()}.tmp`;
    try {
        await writeFile(temporary, contents, { flag: 'wx' });
        await rename(temporary, path);
    } catch (error) {
        await unlink(temporary).catch(() => {});
        throw error;
    }
}

async function enqueue(job) {
    await mkdir(queueDirectory, { recursive: true });
    await writeAtomically(join(queueDirectory, `${Date.now()}-${randomUUID()}.json`), JSON.stringify(job));
}

async function saveUnreadTitle(entry) {
    await mkdir(unreadDirectory, { recursive: true });
    await writeAtomically(join(unreadDirectory, `${Date.now()}-${randomUUID()}.json`), JSON.stringify(entry));
}

async function newestUnreadTitle() {
    const names = await readdir(unreadDirectory).catch(error => {
        if (error.code === 'ENOENT') return [];
        throw error;
    });
    const seenThreads = new Set();
    let title = '';
    for (const name of names.filter(item => /^\d+-[a-f0-9-]+\.json$/.test(item)).sort().reverse()) {
        const path = join(unreadDirectory, name);
        const raw = await readFile(path, 'utf8').catch(() => null);
        if (raw === null) continue;
        let entry;
        try { entry = JSON.parse(raw); }
        catch { /* A damaged record cannot block the other titles. */ }
        if (!entry || typeof entry.indexPath !== 'string' || !threadIdPattern.test(entry.threadId ?? '')
            || !turnIdPattern.test(entry.turnId ?? '') || typeof entry.title !== 'string' || !entry.title.trim()) {
            await unlink(path).catch(() => {});
            continue;
        }
        const thread = `${entry.indexPath}\0${entry.threadId}`;
        if (seenThreads.has(thread)) {
            await unlink(path).catch(() => {});
            continue;
        }
        seenThreads.add(thread);
        const visibility = await notificationVisibility(entry.indexPath, entry.threadId);
        if (visibility === 'unknown') continue;
        let resolved = visibility === 'hidden' || await hasReadTurn(entry.indexPath, entry.threadId, entry.turnId);
        if (resolved === undefined) continue;
        if (!resolved && entry.blockedGoalId) {
            resolved = await readGoal(entry.indexPath, entry.threadId).then(goal =>
                goal?.id !== entry.blockedGoalId || goal?.status !== 'blocked', () => false);
        }
        if (resolved) await unlink(path).catch(() => {});
        else if (!title) title = entry.title;
    }
    return title;
}

async function watchUnreadTitles() {
    let displayed;
    for (;;) {
        try {
            const title = await newestUnreadTitle();
            if (title !== displayed) {
                await writeAtomically(unreadTitlePath, title);
                displayed = title;
            }
        } catch {
            // Retry on the next pass if a file was temporarily unavailable.
        }
        await delay(750);
    }
}

async function findBlockedGoalTurn(indexPath, goal) {
    if (!Number.isFinite(goal.updatedAt)) return undefined;
    const state = await openCodexDatabase(indexPath, 'state');
    let publishedId;
    if (state) {
        try {
            publishedId = state.prepare('SELECT last_published_turn FROM thread_read_receipts WHERE thread_id = ?')
                .get(goal.threadId)?.last_published_turn;
        } finally { state.close(); }
    }
    const history = await openCodexDatabase(indexPath, 'thread_history');
    if (!history) return undefined;
    try {
        const published = publishedId && historyTurn(history, goal.threadId, publishedId);
        const local = history.prepare(`
            SELECT turn_id AS id, status, completed_at AS finishedAt FROM thread_turns
            WHERE thread_id = ? AND (root_turn_id IS NULL OR root_turn_id = turn_id)
            ORDER BY rollout_ordinal DESC LIMIT 1
        `).get(goal.threadId);
        // A dormant local history can refer to an interruption from an unrelated older run.
        const earliest = Math.floor(goal.updatedAt / 1000) - recentTurnSeconds;
        return [published, local].filter(turn => turn?.finishedAt >= earliest &&
            ['completed', 'failed', 'interrupted'].includes(turn.status))
            .sort((left, right) => right.finishedAt - left.finishedAt)[0];
    } finally { history.close(); }
}

async function watchBlockedGoals(indexPath, handled) {
    const observed = new Map();
    for (;;) {
        try {
            const goals = await openCodexDatabase(indexPath, 'goals');
            if (goals) {
                let blocked;
                try {
                    blocked = goals.prepare("SELECT goal_id AS id, thread_id AS threadId, updated_at_ms AS updatedAt FROM thread_goals WHERE status = 'blocked'").all();
                } finally { goals.close(); }
                const current = new Set(blocked.map(goal => goal.id));
                const cutoff = Date.now() - recentTurnSeconds * 1000;
                for (const goal of blocked) {
                    if (observed.get(goal.id) === goal.updatedAt || goal.updatedAt < cutoff || !threadIdPattern.test(goal.threadId)) continue;
                    const turn = await findBlockedGoalTurn(indexPath, goal);
                    if (!turn) continue;
                    const job = {
                        indexPath, threadId: goal.threadId, turnId: turn.id, blockedGoalId: goal.id,
                        summary: '持续任务遇到阻塞，请查看需要处理的事项。',
                    };
                    if (!handled.has(notificationKey(job))) await enqueue(job);
                    observed.set(goal.id, goal.updatedAt);
                }
                for (const id of observed.keys()) if (!current.has(id)) observed.delete(id);
            }
        } catch {
            // A busy Codex database is retried without treating it as a state transition.
        }
        await delay(1000);
    }
}

async function watchCompletedTurns(indexPath, handled) {
    const examined = new Map();
    for (;;) {
        const now = Date.now();
        for (const records of [examined, handled])
            for (const [key, time] of records)
                if (time < now - handledRetentionMs) records.delete(key);
        try {
            const state = await openCodexDatabase(indexPath, 'state');
            if (state) {
                let receipts;
                try {
                    receipts = state.prepare(`
                        SELECT r.thread_id AS threadId, r.last_published_turn AS turnId
                        FROM thread_read_receipts r LEFT JOIN threads t ON t.id = r.thread_id
                        WHERE r.first_unread_turn IS NOT NULL AND r.last_published_turn IS NOT NULL
                            AND COALESCE(t.archived, 0) = 0
                    `).all();
                } finally { state.close(); }
                const history = await openCodexDatabase(indexPath, 'thread_history');
                if (history) {
                    try {
                        const publishedTurn = `
                            SELECT t.thread_id AS threadId, t.status, t.completed_at AS completedAt, i.item_json AS message
                            FROM thread_turns t
                            LEFT JOIN thread_items i ON i.thread_id = t.thread_id AND i.turn_id = t.turn_id
                                AND i.item_id = t.final_agent_item_id AND i.item_type = 'agentMessage'
                        `;
                        const find = history.prepare(`${publishedTurn} WHERE t.thread_id = ? AND t.turn_id = ?`);
                        const findById = history.prepare(`${publishedTurn} WHERE t.turn_id = ? LIMIT 2`);
                        const latest = Math.floor(now / 1000) - 2;
                        const earliest = Math.floor(now / 1000) - recentTurnSeconds;
                        for (const receipt of receipts) {
                            if (!threadIdPattern.test(receipt.threadId) || !turnIdPattern.test(receipt.turnId)) continue;
                            const job = { indexPath, ...receipt };
                            const key = notificationKey(job);
                            if (examined.has(key) || handled.has(key)) continue;
                            let turn = find.get(job.threadId, job.turnId);
                            if (!turn && threadIdPattern.test(job.turnId)) {
                                // A linked chat can publish a receipt for a turn stored under another local thread.
                                const matches = findById.all(job.turnId);
                                if (matches.length === 1) turn = matches[0];
                            }
                            if (!turn || !turn.completedAt || turn.completedAt > latest) continue;
                            if (turn.status !== 'completed' || turn.completedAt < earliest) {
                                examined.set(key, now);
                                continue;
                            }
                            if (!turn.message) continue;
                            let message;
                            try { message = JSON.parse(turn.message); }
                            catch { examined.set(key, now); continue; }
                            const body = typeof message.text === 'string' ? message.text : '';
                            await enqueue({
                                ...job,
                                summary: readSpokenSummary(body),
                                needsReply: hasReplyRequest(body) || (Array.isArray(message.questions) && message.questions.length > 0),
                            });
                            examined.set(key, now);
                        }
                    } finally { history.close(); }
                }
            }
        } catch {
            // The next pass retries if Codex is publishing a turn or its schema is unavailable.
        }
        await delay(1250);
    }
}

async function workQueue() {
    let queueReady = false;
    const listener = createServer(socket => {
        socket.on('error', () => {});
        socket.end(queueReady ? 'ready' : 'waiting');
    });
    try {
        await new Promise((resolve, reject) => {
            listener.once('error', reject);
            listener.listen(workerPipe, resolve);
        });
    } catch (error) {
        if (error.code === 'EADDRINUSE') return;
        throw error;
    }

    const handled = await loadHandledTurns();
    const diagnostics = await readFile(diagnosticsPath, 'utf8').then(raw => {
        const entries = JSON.parse(raw);
        return Array.isArray(entries) ? entries.slice(-diagnosticsLimit) : [];
    }).catch(() => []);
    const handoffs = new Map();
    const streamer = createM5Streamer();
    let watcher;
    let queueChanged = false;
    let wakeQueue;
    function startQueueWatch() {
        if (watcher) return;
        try {
            const current = watch(queueDirectory, (_, name) => {
                if (name && !queueEntryPattern.test(name)) return;
                if (wakeQueue) wakeQueue();
                else queueChanged = true;
            });
            watcher = current;
            current.on('error', () => {
                current.close();
                if (watcher === current) watcher = undefined;
            });
        } catch { /* The periodic scan also covers unavailable file notifications. */ }
    }
    function waitForQueue() {
        if (queueChanged) {
            queueChanged = false;
            return;
        }
        const now = performance.now();
        let wait = handoffs.size ? 125 : 250;
        for (const handoff of handoffs.values()) {
            if (handoff.readyAt > now) wait = Math.min(wait, Math.ceil(handoff.readyAt - now));
        }
        return new Promise(resolve => {
            const timer = setTimeout(wake, wait);
            function wake() {
                clearTimeout(timer);
                wakeQueue = undefined;
                resolve();
            }
            wakeQueue = wake;
        });
    }
    void watchUnreadTitles();
    void watchDraftActivity(defaultIndex);
    void watchBlockedGoals(defaultIndex, handled);
    void watchCompletedTurns(defaultIndex, handled);
    for (;;) {
        void streamer.warm();
        let entries;
        try {
            await mkdir(queueDirectory, { recursive: true });
            startQueueWatch();
            entries = await readdir(queueDirectory);
            queueReady = true;
        } catch {
            queueReady = false;
            await delay(500);
            continue;
        }
        for (const name of entries.filter(item => queueEntryPattern.test(item)).sort()) {
            const path = join(queueDirectory, name);
            const raw = await readFile(path, 'utf8').catch(() => null);
            if (raw === null) continue;
            let key = null;
            let outcome = 'invalid-event';
            try {
                const job = JSON.parse(raw);
                if (typeof job?.indexPath === 'string' && threadIdPattern.test(job?.threadId ?? '')) {
                    key = notificationKey(job);
                    if (!handoffs.has(name)) handoffs.set(name, {});
                    const result = await speak(job, undefined, handled, handoffs.get(name), streamer);
                    const enqueuedAt = Number(name.split('-', 1)[0]);
                    if (result === 'waiting' || (result === 'retry' && Date.now() - enqueuedAt < recentTurnSeconds * 1000)) continue;
                    outcome = result === 'retry' ? 'metadata-timeout' : result?.outcome || result || 'outcome-unavailable';
                    if (result?.handled && key) {
                        handled.set(key, Date.now());
                        await writeAtomically(handledPath, JSON.stringify([...handled])).catch(() => {
                            process.stderr.write('Could not save handled Codex turns.\n');
                        });
                    }
                }
            } catch {
                outcome = 'processing-error';
                process.stderr.write('Codex voice queue item failed.\n');
            }
            diagnostics.push({ key, at: Date.now(), outcome });
            if (diagnostics.length > diagnosticsLimit) diagnostics.shift();
            await writeAtomically(diagnosticsPath, JSON.stringify(diagnostics)).catch(() => {});
            await streamer.release(handoffs.get(name)?.stream);
            handoffs.delete(name);
            await unlink(path).catch(() => {});
        }
        await waitForQueue();
    }
}

async function main(args) {
    const mode = args[0];
    if (mode === '--should-skip' || mode === '--should-stop') {
        const fade = await announcementStopFade(args[1], args[2], args[3], mode === '--should-stop', args[4]);
        if (args[5] === '--fade' && fade !== null) process.stdout.write(String(fade));
        process.exitCode = fade === null ? 1 : 0;
        return;
    }
    if (mode === '--is-read') {
        process.exitCode = await hasReadTurn(args[1], args[2], args[3]) ? 0 : 1;
        return;
    }
    if (mode === '--replay') {
        const volume = await readVolume();
        if (volume > 0) await playSpeech(volume, { CODEX_VOICE_REPLAY: '1' });
        return;
    }
    if (mode === '--worker') return workQueue();
    if (mode === '--start-worker') return startWorker();
    if (mode === '--status') {
        const state = await workerState();
        const detail = state === 'waiting' ? 'waiting for the queue' : state;
        process.stdout.write(`Voice worker ${detail}.\n`);
        process.exitCode = state === 'ready' ? 0 : 1;
        return;
    }

    const test = mode === '--preview' || mode === '--speak-test';
    const entries = test ? args.slice(1) : args;
    const [indexPath, ...notificationArgs] = entries.length === 1 ? [defaultIndex, ...entries] : entries;
    const payload = notificationArgs.pop();
    const [originalExecutable, ...originalArgs] = notificationArgs;
    if (!test && originalExecutable && payload) {
        const original = spawn(originalExecutable, [...originalArgs, payload], {
            detached: true, stdio: 'ignore', windowsHide: true,
        });
        original.on('error', () => {});
        original.unref();
    }

    if (!payload) return;
    const event = JSON.parse(payload);
    const threadId = event['thread-id'];
    if (event.type !== 'agent-turn-complete' || typeof threadId !== 'string' || !threadIdPattern.test(threadId)) return;
    const job = {
        indexPath: indexPath || defaultIndex,
        threadId: threadId.toLowerCase(),
        turnId: typeof event['turn-id'] === 'string' && turnIdPattern.test(event['turn-id']) ? event['turn-id'] : undefined,
        summary: readSpokenSummary(event['last-assistant-message']),
        needsReply: hasReplyRequest(event['last-assistant-message']),
    };
    if (test) return speak(job, mode);

    try { await enqueue(job); }
    catch { return speak(job); }
    await startWorker();
}

main(process.argv.slice(2)).catch(() => {
    process.stderr.write('Codex voice notification failed.\n');
    process.exitCode = 1;
});
