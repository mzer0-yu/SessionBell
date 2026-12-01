const assert = require('node:assert/strict');
const { spawn, spawnSync } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');
const { DatabaseSync } = require('node:sqlite');
const { test } = require('node:test');
const { setTimeout: delay } = require('node:timers/promises');

test('recent draft edits silence only that Codex session', { skip: process.platform !== 'win32' }, async () => {
    const repo = path.join(__dirname, '..');
    const dist = path.join(repo, 'dist');
    fs.mkdirSync(dist, { recursive: true });
    const root = fs.mkdtempSync(path.join(dist, 'draft-test-'));
    const script = path.join(root, 'notify.cjs');
    const index = path.join(root, 'session_index.jsonl');
    const activity = path.join(root, 'draft-activity.json');
    const first = '00000000-0000-0000-0000-000000000001';
    const second = '00000000-0000-0000-0000-000000000002';
    const env = { ...process.env, CODEX_HOME: root };
    const settings = new DatabaseSync(path.join(root, '.codex-global-state.sqlite'));
    const state = new DatabaseSync(path.join(root, 'state_1.sqlite'));
    let worker;

    async function waitFor(predicate) {
        for (let attempt = 0; attempt < 60; attempt++) {
            if (predicate()) return;
            await delay(100);
        }
        assert.fail('Expected draft activity state was not published.');
    }

    function marker() {
        try { return JSON.parse(fs.readFileSync(activity, 'utf8')); }
        catch { return null; }
    }

    function stop(thread, mode = '--should-stop', indexPath = index) {
        const output = spawnSync(process.execPath, ['--no-warnings', script, mode, indexPath, thread, 'turn-1', '-', '--fade'],
            { env, windowsHide: true, encoding: 'utf8' });
        assert.equal(output.stderr, '');
        assert.ok(output.status === 0 || output.status === 1);
        return output.status === 0 ? Number(output.stdout) : null;
    }

    try {
        fs.copyFileSync(path.join(repo, 'notify.cjs'), script);
        fs.writeFileSync(index, '');
        fs.writeFileSync(path.join(root, 'read-stop.txt'), 'continue');
        fs.writeFileSync(path.join(root, 'volume.txt'), '0');
        state.exec('CREATE TABLE threads(id TEXT PRIMARY KEY, name TEXT, archived INT, attached_thread_parent_id TEXT); CREATE TABLE thread_read_receipts(thread_id TEXT, first_unread_turn TEXT, last_published_turn TEXT)');
        const thread = state.prepare('INSERT INTO threads VALUES (?, NULL, 0, NULL)');
        thread.run(first);
        thread.run(second);
        settings.exec('CREATE TABLE settings(scope TEXT, key TEXT, value TEXT, PRIMARY KEY(scope, key))');
        const update = settings.prepare("INSERT OR REPLACE INTO settings VALUES ('atom', 'composer-prompt-drafts-v2', ?)");
        const oldDraft = { prompt: 'fixture static draft' };
        update.run(JSON.stringify({ ['local:' + first]: oldDraft }));
        worker = spawn(process.execPath, ['--no-warnings', script, '--worker'], { env, windowsHide: true, stdio: 'ignore' });
        await waitFor(() => marker() !== null);
        assert.deepEqual(marker(), {});
        assert.equal(stop(first), null, 'a static draft must not silence playback');
        update.run(JSON.stringify({ ['local:' + first]: { draft: { prompt: { document: {
            type: 'doc', content: [{ type: 'paragraph', content: [{ type: 'text', text: 'fixture replacement' }] }],
        } } } } }));
        await waitFor(() => marker()?.[first] > Date.now());
        assert.equal(stop(first), 80);
        assert.equal(stop(first, '--should-skip'), 0);
        assert.equal(stop(second), null);
        assert.equal(stop(first, '--should-stop', path.join(root, 'other-index.jsonl')), null);
        assert.deepEqual(Object.keys(marker()), [first]);
        assert.equal(typeof marker()[first], 'number');
        update.run('{}');
        await waitFor(() => !marker()?.[first]);
        assert.equal(stop(first), null);
    } finally {
        settings.close();
        state.close();
        if (worker && worker.exitCode === null && worker.signalCode === null) {
            const exited = once(worker, 'exit');
            worker.kill();
            await exited;
        }
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
});
