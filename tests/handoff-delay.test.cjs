const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');
const { DatabaseSync } = require('node:sqlite');
const { test } = require('node:test');
const { setTimeout: delay } = require('node:timers/promises');

test('queue confirmation delay is configurable and keeps the pending-work check', {
    skip: process.platform !== 'win32',
}, async () => {
    const repo = path.join(__dirname, '..');
    const dist = path.join(repo, 'dist');
    fs.mkdirSync(dist, { recursive: true });
    const root = fs.mkdtempSync(path.join(dist, 'handoff-test-'));
    const notify = path.join(root, 'notify.cjs');
    const index = path.join(root, 'session_index.jsonl');
    const queue = path.join(root, 'queue');
    const setting = path.join(root, 'handoff-delay-ms.txt');
    const diagnostics = path.join(root, 'announcement-diagnostics.json');
    const threadId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const state = new DatabaseSync(path.join(root, 'state_1.sqlite'));
    const work = new DatabaseSync(path.join(root, 'queue_1.sqlite'));
    let worker;
    let count = 0;

    async function waitFor(get) {
        const deadline = performance.now() + 6000;
        while (performance.now() < deadline) {
            const result = get();
            if (result) return result;
            await delay(25);
        }
        assert.fail('The worker did not publish the expected notification result.');
    }

    async function enqueue(turnId, duringWait) {
        const started = Date.now();
        const name = started + '-11111111-1111-1111-1111-111111111111.json';
        const staging = path.join(queue, name + '.tmp');
        fs.writeFileSync(staging, JSON.stringify({ threadId, turnId, indexPath: index }));
        fs.renameSync(staging, path.join(queue, name));
        if (duringWait) await duringWait();
        const position = count++;
        const result = await waitFor(() => {
            try { return JSON.parse(fs.readFileSync(diagnostics, 'utf8'))[position]; }
            catch { return undefined; }
        });
        return { elapsed: result.at - started, outcome: result.outcome };
    }

    try {
        state.exec('CREATE TABLE threads(id TEXT PRIMARY KEY, name TEXT, archived INT, attached_thread_parent_id TEXT);' +
            'CREATE TABLE thread_read_receipts(thread_id TEXT, first_unread_turn TEXT, last_published_turn TEXT)');
        state.prepare('INSERT INTO threads VALUES (?, NULL, 0, NULL)').run(threadId);
        work.exec('CREATE TABLE queued_items(thread_id TEXT)');
        fs.copyFileSync(path.join(repo, 'notify.cjs'), notify);
        fs.writeFileSync(index, JSON.stringify({ id: threadId, thread_name: 'Queue confirmation' }) + '\n');
        fs.writeFileSync(path.join(root, 'volume.txt'), '0');
        fs.writeFileSync(setting, '0');
        worker = spawn(process.execPath, ['--no-warnings', notify, '--worker'], {
            env: { ...process.env, CODEX_HOME: root }, windowsHide: true, stdio: 'ignore',
        });
        await waitFor(() => fs.existsSync(queue));

        const immediate = await enqueue('immediate-turn');
        assert.equal(immediate.outcome, 'muted');
        assert.ok(immediate.elapsed < 1250, 'Zero must remove the default grace period.');

        fs.writeFileSync(setting, '650');
        const custom = await enqueue('custom-turn', async () => {
            await delay(250);
            work.prepare('INSERT INTO queued_items VALUES (?)').run(threadId);
        });
        assert.equal(custom.outcome, 'session-still-working');
        assert.ok(custom.elapsed >= 600, 'The new grace period must apply without restarting the worker.');
        work.exec('DELETE FROM queued_items');

        fs.writeFileSync(setting, '-12');
        const invalid = await enqueue('invalid-turn');
        assert.equal(invalid.outcome, 'muted');
        assert.ok(invalid.elapsed >= 1750, 'An invalid delay must use the default.');
    } finally {
        if (worker && worker.exitCode === null && worker.signalCode === null) {
            const exited = once(worker, 'exit');
            worker.kill();
            await exited;
        }
        state.close();
        work.close();
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
});
