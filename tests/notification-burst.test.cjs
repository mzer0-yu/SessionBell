const assert = require('node:assert/strict');
const { spawn, spawnSync } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');
const { DatabaseSync } = require('node:sqlite');
const { test } = require('node:test');
const { setTimeout: delay } = require('node:timers/promises');

test('simultaneous completions bypass a session whose title is not ready', { skip: process.platform !== 'win32' }, async () => {
    const repository = path.join(__dirname, '..');
    const dist = path.join(repository, 'dist');
    fs.mkdirSync(dist, { recursive: true });
    const root = fs.mkdtempSync(path.join(dist, 'burst-test-'));
    const script = path.join(root, 'notify.cjs');
    const index = path.join(root, 'session_index.jsonl');
    const unread = path.join(root, 'unread');
    const queue = path.join(root, 'queue');
    const thread = n => '00000000-0000-0000-0000-00000000000' + n;
    const ids = [1, 2, 3, 4, 5].map(thread);
    const [missing, first, second, openedWhileWaiting, hasPendingWork] = ids;
    const env = { ...process.env, CODEX_HOME: root };
    const database = new DatabaseSync(path.join(root, 'state_1.sqlite'));
    const queueDatabase = new DatabaseSync(path.join(root, 'queue_1.sqlite'));
    let worker;
    const initialTime = Date.now();

    function enqueue(threadId, turnId, slot) {
        const filename = [initialTime + slot, '11111111-1111-1111-1111-111111111111.json'].join('-');
        fs.writeFileSync(path.join(queue, filename), JSON.stringify({ threadId, turnId, indexPath: index }));
    }

    function updateIndex(entries) {
        fs.writeFileSync(index, entries.map(([id, thread_name]) => JSON.stringify({ id, thread_name })).join('\n'));
    }

    function readNotices() {
        if (!fs.existsSync(unread)) return [];
        return fs.readdirSync(unread).filter(name => name.endsWith('.json'))
            .map(name => JSON.parse(fs.readFileSync(path.join(unread, name), 'utf8')));
    }

    async function waitFor(predicate, seconds, message) {
        for (let i = 0; i < seconds * 10; i++) {
            if (predicate()) return;
            await delay(100);
        }
        assert.fail(message);
    }

    try {
        fs.copyFileSync(path.join(repository, 'notify.cjs'), script);
        fs.writeFileSync(path.join(root, 'volume.txt'), '0');
        fs.mkdirSync(queue);
        database.exec('CREATE TABLE threads(id TEXT PRIMARY KEY, name TEXT, archived INT, attached_thread_parent_id TEXT); CREATE TABLE thread_read_receipts(thread_id TEXT, first_unread_turn TEXT, last_published_turn TEXT)');
        const insert = database.prepare('INSERT INTO threads VALUES (?, NULL, 0, NULL)');
        for (const id of ids) insert.run(id);
        queueDatabase.exec('CREATE TABLE queued_items(thread_id TEXT)');
        queueDatabase.prepare('INSERT INTO queued_items VALUES (?)').run(hasPendingWork);
        updateIndex([[first, 'First'], [second, 'Second'], [openedWhileWaiting, 'Read'], [hasPendingWork, 'Pending']]);
        enqueue(missing, 'missing-title', 1);
        enqueue(first, 'first-turn', 2);
        enqueue(second, 'second-turn', 3);
        enqueue(first, 'first-turn', 4);
        enqueue(openedWhileWaiting, 'read-turn', 5);
        enqueue(hasPendingWork, 'intermediate-turn', 6);
        worker = spawn(process.execPath, ['--no-warnings', script, '--worker'], { env, windowsHide: true, stdio: 'ignore' });
        await delay(600);
        database.prepare('INSERT INTO thread_read_receipts VALUES (?, NULL, ?)').run(openedWhileWaiting, 'read-turn');
        await waitFor(() => readNotices().length >= 2, 8, 'Expected two distinct notifications.');
        assert.deepEqual(readNotices().map(notice => notice.title).sort(), ['First', 'Second']);
        await waitFor(() => fs.readdirSync(queue).filter(name => name.endsWith('.json')).length === 1,
            3, 'Only the completion awaiting a title should remain queued.');
        updateIndex([[missing, 'Delayed'], [first, 'First'], [second, 'Second']]);
        await waitFor(() => readNotices().length >= 3, 5, 'Expected the delayed title to be recovered.');
        assert.deepEqual(readNotices().map(notice => notice.title).sort(), ['Delayed', 'First', 'Second']);
        const decisions = JSON.parse(fs.readFileSync(path.join(root, 'announcement-diagnostics.json'), 'utf8'));
        for (const outcome of ['already-read', 'session-still-working', 'duplicate', 'muted']) {
            assert.ok(decisions.some(entry => entry.outcome === outcome), 'Missing diagnostic outcome: ' + outcome);
        }
        assert.ok(decisions.every(entry => Object.keys(entry).sort().join(',') === 'at,key,outcome'));
        assert.equal(spawnSync(process.execPath, ['--no-warnings', script, '--status'], { env, windowsHide: true }).status, 0);
    } finally {
        database.close();
        queueDatabase.close();
        if (worker && worker.exitCode === null && worker.signalCode === null) {
            const exited = once(worker, 'exit');
            worker.kill();
            await exited;
        }
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
});
