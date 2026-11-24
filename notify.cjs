const { spawn } = require('node:child_process');
const { createHash, randomUUID } = require('node:crypto');
const { mkdir, readFile, readdir, rename, unlink, writeFile } = require('node:fs/promises');
const { createConnection, createServer } = require('node:net');
const { homedir } = require('node:os');
const { dirname, join } = require('node:path');
const { setTimeout: delay } = require('node:timers/promises');

const queueDirectory = join(__dirname, 'queue');
const defaultIndex = join(process.env.CODEX_HOME || join(homedir(), '.codex'), 'session_index.jsonl');
const workerId = createHash('sha256').update(__dirname.toLowerCase()).digest('hex').slice(0, 24);
const workerPipe = `\\\\.\\pipe\\codex-session-voice-${workerId}`;
const threadIdPattern = /^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i;
const turnIdPattern = /^[\w-]{1,160}$/;

const speechCommand = String.raw`
$ErrorActionPreference = 'Stop'

function Test-VoiceViewed {
    if (!$env:CODEX_VOICE_READ_TURN) { return $false }
    & $env:CODEX_VOICE_NODE --no-warnings $env:CODEX_VOICE_SCRIPT --is-read $env:CODEX_VOICE_INDEX $env:CODEX_VOICE_THREAD $env:CODEX_VOICE_READ_TURN
    return $LASTEXITCODE -eq 0
}

function Play-VoiceAudio($audio) {
    $runtime = Join-Path $env:CODEX_VOICE_DIRECTORY 'desktop-pet\VoicePlayer.exe'
    if (Test-Path -LiteralPath $runtime) {
        $volumePath = Join-Path $env:CODEX_VOICE_DIRECTORY 'volume.txt'
        if ($env:CODEX_VOICE_READ_TURN) {
            if (Test-VoiceViewed) { return $false }
            $stopName = 'Local\CodexVoiceSeen-' + [guid]::NewGuid().ToString('N')
            $stop = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $stopName)
            $player = $null
            try {
                $arguments = @(('"' + $audio + '"'), ('"' + $volumePath + '"'), $stopName)
                $player = Start-Process -FilePath $runtime -ArgumentList $arguments -WindowStyle Hidden -PassThru
                $viewed = $false
                while (!$player.WaitForExit(250)) {
                    if (!$viewed -and (Test-VoiceViewed)) {
                        $viewed = $true
                        [void]$stop.Set()
                    }
                }
                if ($viewed) { return $false }
                if ($player.ExitCode -eq 0) { return $true }
            } finally {
                $stop.Dispose()
                if ($player) { $player.Dispose() }
            }
        } else {
            & $runtime $audio $volumePath
            if ($LASTEXITCODE -eq 0) { return $true }
        }
    }
    if (Test-VoiceViewed) { return $false }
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

function Play-Announcement($audio) {
    if (Test-VoiceViewed) { return }
    if (!(Play-VoiceAudio $audio)) { return }
    if ($env:CODEX_VOICE_TEST) { return }
    $latest = Join-Path $env:CODEX_VOICE_DIRECTORY 'last-announcement.wav'
    $stage = $latest + '.' + [guid]::NewGuid() + '.tmp'
    try {
        [IO.File]::Copy($audio, $stage)
        if ([IO.File]::Exists($latest)) { [IO.File]::Replace($stage, $latest, $null) }
        else { [IO.File]::Move($stage, $latest) }
    } catch {
        [Console]::Error.WriteLine('Could not save the last voice announcement.')
    } finally {
        try { [IO.File]::Delete($stage) } catch {}
    }
}

function Invoke-NeuralSpeech($engineDirectory, $modelRelativePath) {
    $python = Join-Path $engineDirectory 'venv\Scripts\python.exe'
    $script = Join-Path $engineDirectory 'speak.py'
    $model = Join-Path $engineDirectory $modelRelativePath
    if (!(Test-Path -LiteralPath $python) -or !(Test-Path -LiteralPath $script) -or !(Test-Path -LiteralPath $model)) {
        return $false
    }

    $audio = Join-Path ([System.IO.Path]::GetTempPath()) ("codex-voice-" + [guid]::NewGuid() + '.wav')
    try {
        $ErrorActionPreference = 'Continue'
        & $python $script $audio 2>&1 | ForEach-Object {
            if ($env:CODEX_VOICE_TEST) { [Console]::Error.WriteLine([string]$_) }
        }
        $ErrorActionPreference = 'Stop'
        if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $audio)) { return $false }
        Play-Announcement $audio
        return $true
    } catch {
        if ($env:CODEX_VOICE_TEST) { [Console]::Error.WriteLine($_.Exception.Message) }
        return $false
    } finally {
        [System.IO.File]::Delete($audio)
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
        Play-VoiceAudio $latest | Out-Null
        return
    }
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
            if (Test-VoiceViewed) { return }
            $speaker.SetOutputToDefaultAudioDevice()
            $speaker.Volume = [Math]::Min(100, [int]$env:CODEX_VOICE_GAIN)
            $speaker.Speak($env:CODEX_VOICE_SENTENCE)
        } finally {
            $speaker.SetOutputToNull()
            [IO.File]::Delete($audio)
        }
    } finally { $speaker.Dispose() }
} finally {
    if ($ownsMutex) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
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
    const paragraph = marked || lines.find(line => !/^(?:[#>|<]|[-*+] |\d+[.)] )/.test(line));
    if (!paragraph) return '';

    const text = cleanTitle(paragraph.replace(/\[([^\]]+)\]\([^)]*\)/g, '$1').replace(/[`*_]/g, ''));
    const firstSentence = text.match(/^.*?(?:[。！？]|[.!?](?=\s|$)|$)/u)?.[0];
    const content = firstSentence?.replace(/[。！？.!?]+$/u, '');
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

async function findTitle(indexPath, threadId) {
    const indexed = await readIndexedTitle(indexPath, threadId);
    if (indexed) return indexed;

    const stateDirectory = dirname(indexPath);
    const entries = await readdir(stateDirectory).catch(() => []);
    const stateFile = latestDatabase(entries, 'state');
    const statePath = stateFile ? join(stateDirectory, stateFile) : null;
    for (let attempt = 0; attempt <= 24; attempt++) {
        if (statePath) {
            // `name` is the session name. `title` can contain the first prompt.
            try {
                const { DatabaseSync } = require('node:sqlite');
                const state = new DatabaseSync(statePath, { readOnly: true });
                try {
                    const name = cleanTitle(state.prepare('SELECT name FROM threads WHERE id = ?').get(threadId)?.name);
                    if (name) return name;
                } finally { state.close(); }
            } catch { /* The index is still available while the database is busy or being upgraded. */ }
        }
        if (attempt === 24) break;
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
        const state = new DatabaseSync(join(directory, stateFile), { readOnly: true });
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
        const history = new DatabaseSync(join(directory, historyFile), { readOnly: true });
        try {
            const order = history.prepare('SELECT rollout_ordinal FROM thread_turns WHERE thread_id = ? AND turn_id = ?');
            const target = order.get(threadId, turnId);
            const seenThrough = order.get(threadId, boundary);
            return Boolean(target && seenThrough && target.rollout_ordinal < seenThrough.rollout_ordinal);
        } finally { history.close(); }
    } catch { return false; }
}

function run(executable, args, options) {
    return new Promise((resolve, reject) => {
        const child = spawn(executable, args, options);
        child.once('error', reject);
        child.once('exit', (code, signal) => {
            if (code === 0) resolve();
            else reject(new Error(`Child process failed (${code ?? signal})`));
        });
    });
}

async function readVolume() {
    const volumeText = (await readFile(join(__dirname, 'volume.txt'), 'utf8').catch(() => '')).trim();
    return /^\d{1,3}$/.test(volumeText) && Number(volumeText) <= 200 ? Number(volumeText) : 100;
}

function playSpeech(volume, options, test = false) {
    return run(join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe'), [
        '-NoProfile', '-NonInteractive', '-EncodedCommand', Buffer.from(speechCommand, 'utf16le').toString('base64'),
    ], {
        stdio: test ? 'inherit' : 'ignore', windowsHide: true,
        env: {
            ...process.env,
            CODEX_VOICE_DIRECTORY: __dirname,
            CODEX_VOICE_TEST: test ? '1' : '',
            CODEX_VOICE_VOLUME: '100',
            CODEX_VOICE_GAIN: String(volume),
            CODEX_VOICE_REPLAY: '',
            CODEX_VOICE_READ_TURN: '',
            ...options,
        },
    });
}

async function speak({ indexPath, threadId, turnId, summary }, mode) {
    const test = mode === '--preview' || mode === '--speak-test';
    const volume = await readVolume();
    if (mode === '--speak-test') process.stdout.write(`Volume: ${volume}\n`);
    if (volume === 0 && mode !== '--preview') return;

    const index = indexPath || defaultIndex;
    if (!test && await hasReadTurn(index, threadId, turnId)) return;
    const indexedTitle = await findTitle(index, threadId.toLowerCase());
    if (!indexedTitle) return;
    const title = indexedTitle.replace(/^\[[^\[\]]+\]\s*/, '') || indexedTitle;
    const requestedStyle = (await readFile(join(__dirname, 'style.txt'), 'utf8').catch(() => '')).trim();
    const style = ['温柔', '轻快', '沉稳'].includes(requestedStyle) ? requestedStyle : '温柔';
    const sentence = `${title.replace(/[。！？.!?]+$/u, '')}。${cleanTitle(summary) || '本轮结束。'}`;
    if (test) process.stdout.write(`${sentence}\n`);
    if (mode === '--preview') return;

    const engineSetting = (await readFile(join(__dirname, 'engine.txt'), 'utf8').catch(() => '')).trim();
    const engine = engineSetting === 'FireRedTTS3' ? 'FireRedTTS3' : 'M5-TTS';

    await playSpeech(volume, {
        CODEX_VOICE_ENGINE: engine,
        CODEX_VOICE_SENTENCE: sentence,
        CODEX_VOICE_STYLE: style,
        ...(!test && turnId ? {
            CODEX_VOICE_NODE: process.execPath,
            CODEX_VOICE_SCRIPT: __filename,
            CODEX_VOICE_INDEX: index,
            CODEX_VOICE_THREAD: threadId,
            CODEX_VOICE_READ_TURN: turnId,
        } : {}),
    }, test);
}

function workerAvailable() {
    return new Promise(resolve => {
        const socket = createConnection(workerPipe);
        socket.once('connect', () => { socket.destroy(); resolve(true); });
        socket.once('error', () => resolve(false));
        socket.setTimeout(250, () => { socket.destroy(); resolve(false); });
    });
}

async function startWorker() {
    if (await workerAvailable()) return;
    const worker = spawn(process.execPath, [__filename, '--worker'], {
        detached: true, stdio: 'ignore', windowsHide: true, cwd: __dirname,
    });
    worker.on('error', () => {});
    worker.unref();
}

async function enqueue(job) {
    await mkdir(queueDirectory, { recursive: true });
    const path = join(queueDirectory, `${Date.now()}-${randomUUID()}`);
    const temporary = `${path}.tmp`;
    try {
        await writeFile(temporary, JSON.stringify(job), { flag: 'wx' });
        await rename(temporary, `${path}.json`);
    } catch (error) {
        await unlink(temporary).catch(() => {});
        throw error;
    }
}

async function workQueue() {
    const listener = createServer(socket => socket.destroy());
    try {
        await new Promise((resolve, reject) => {
            listener.once('error', reject);
            listener.listen(workerPipe, resolve);
        });
    } catch (error) {
        if (error.code === 'EADDRINUSE') return;
        throw error;
    }

    await mkdir(queueDirectory, { recursive: true });
    for (;;) {
        const entries = await readdir(queueDirectory);
        for (const name of entries.filter(item => /^\d+-[a-f0-9-]+\.json$/.test(item)).sort()) {
            const path = join(queueDirectory, name);
            try {
                const job = JSON.parse(await readFile(path, 'utf8'));
                if (typeof job?.indexPath === 'string' && threadIdPattern.test(job?.threadId ?? '')) {
                    await speak(job);
                }
            } catch {
                process.stderr.write('Codex voice queue item failed.\n');
            }
            await unlink(path).catch(() => {});
        }
        await delay(500);
    }
}

async function main(args) {
    const mode = args[0];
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
        const ready = await workerAvailable();
        process.stdout.write(ready ? 'Voice worker ready.\n' : 'Voice worker stopped.\n');
        process.exitCode = ready ? 0 : 1;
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
