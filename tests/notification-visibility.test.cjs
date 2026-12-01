const assert = require('node:assert/strict');
const { spawn, spawnSync } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');
const { DatabaseSync } = require('node:sqlite');
const { test } = require('node:test');
const { setTimeout: delay } = require('node:timers/promises');

test('only identified standalone Codex threads produce notifications', { skip: process.platform !== 'win32' }, async () => {
    const repository = path.join(__dirname, '..');
    const fixtures = path.join(repository, 'dist');
    fs.mkdirSync(fixtures, { recursive: true });
    const root = fs.mkdtempSync(path.join(fixtures, 'notification-test-'));
    const script = path.join(root, 'notify.cjs');
    const index = path.join(root, 'session_index.jsonl');
    const unread = path.join(root, 'unread');
    const queue = path.join(root, 'queue');
    const parent = '00000000-0000-0000-0000-000000000001';
    const child = '00000000-0000-0000-0000-000000000002';
    const delayed = '00000000-0000-0000-0000-000000000003';
    const legacy = '00000000-0000-0000-0000-000000000004';
    const suffix = '11111111-1111-1111-1111-111111111111.json';
    const cachedChild = path.join(unread, '1-' + suffix);
    const display = () => fs.readFileSync(path.join(root, 'unread-title.txt'), 'utf8');
    const env = { ...process.env, CODEX_HOME: root };
    let worker;
    let database;

    async function waitFor(label, predicate) {
        for (let attempt = 0; attempt < 100; attempt++) {
            if (predicate()) return;
            await delay(100);
        }
        assert.fail(label);
    }

    function send(threadId, turnId, summary = '') {
        const event = {
            type: 'agent-turn-complete', 'thread-id': threadId, 'turn-id': turnId, 'last-assistant-message': summary,
        };
        const result = spawnSync(process.execPath, ['--no-warnings', script, index, JSON.stringify(event)], {
            env, windowsHide: true,
        });
        assert.equal(result.status, 0, result.stderr?.toString());
    }

    function playbackCheck(mode, threadId, turnId, goalId = '-', reportFade = false) {
        const args = ['--no-warnings', script, mode, index, threadId, turnId, goalId];
        if (reportFade) args.push('--fade');
        const result = spawnSync(process.execPath, args, {
            env, windowsHide: true,
        });
        assert.equal(result.stderr?.toString(), '');
        assert.ok(result.status === 0 || result.status === 1);
        if (reportFade) return result.status === 0 ? result.stdout.toString() : null;
        return result.status === 0;
    }

    try {
        fs.copyFileSync(path.join(repository, 'notify.cjs'), script);
        fs.writeFileSync(path.join(root, 'volume.txt'), '0');
        fs.writeFileSync(index, [[parent, 'Parent'], [child, 'Attached'], [delayed, 'Delayed'], [legacy, 'Legacy']]
            .map(([id, thread_name]) => JSON.stringify({ id, thread_name })).join('\n'));
        const preview = spawnSync(process.execPath, ['--no-warnings', script, '--preview', index, JSON.stringify({
            type: 'agent-turn-complete',
            'thread-id': parent,
            'last-assistant-message': '本轮检查通过。\n<!-- 语音摘要：旧摘要。 -->',
        })], { env, windowsHide: true, encoding: 'utf8' });
        assert.equal(preview.status, 0);
        assert.equal(preview.stdout.trim(), 'Parent。本轮检查通过。');
        for (const [reply, expected] of [
            ['已完成 U.S. 兼容性检查。其余稍后处理。', '已完成 U.S. 兼容性检查。'],
            ['已完成 ASP.NET 8.0 回归. 其余稍后处理。', '已完成 ASP.NET 8.0 回归。'],
            ['Checked Dr. Morgan’s result. Try again tomorrow.', 'Checked Dr. Morgan’s result。'],
            ['已确认「全部通过。」下一轮继续。', '已确认「全部通过」。'],
        ]) {
            const spoken = spawnSync(process.execPath, ['--no-warnings', script, '--preview', index, JSON.stringify({
                type: 'agent-turn-complete',
                'thread-id': parent,
                'last-assistant-message': reply,
            })], { env, windowsHide: true, encoding: 'utf8' });
            assert.equal(spoken.status, 0);
            assert.equal(spoken.stdout.trim(), "Parent。" + expected);
        }
        fs.mkdirSync(unread);
        fs.writeFileSync(cachedChild, JSON.stringify({ indexPath: index, threadId: child, turnId: 'old', title: 'Attached' }));
        worker = spawn(process.execPath, ['--no-warnings', script, '--worker'], { env, windowsHide: true, stdio: 'ignore' });
        await waitFor('unverified cached title must be hidden', () =>
            fs.existsSync(path.join(root, 'unread-title.txt')) && display() === '');
        assert.ok(fs.existsSync(cachedChild));
        send(child, 'child-new');
        send(delayed, 'delayed-new');
        await delay(2300);
        assert.equal(fs.readdirSync(queue).length, 2);
        assert.equal(display(), '');

        const expired = path.join(queue, `${Date.now() - 121_000}-${suffix}`);
        fs.writeFileSync(expired, JSON.stringify({ indexPath: index, threadId: legacy, turnId: 'expired' }));
        await waitFor('unconfirmed notifications expire', () => !fs.existsSync(expired));

        database = new DatabaseSync(path.join(root, 'state_1.sqlite'));
        database.exec(`
            CREATE TABLE threads(id TEXT PRIMARY KEY, archived INTEGER, attached_thread_parent_id TEXT);
            CREATE TABLE thread_read_receipts(thread_id TEXT PRIMARY KEY, first_unread_turn TEXT, last_published_turn TEXT);
        `);
        const insert = database.prepare('INSERT INTO threads VALUES (?, 0, ?)');
        insert.run(parent, null);
        insert.run(child, parent);
        send(parent, 'parent-new');
        await waitFor('known parent must bypass an unresolved item', () => display() === 'Parent');
        assert.ok(!fs.existsSync(cachedChild));
        const published = database.prepare('INSERT INTO thread_read_receipts VALUES (?, NULL, ?)');
        published.run(parent, 'parent-new');
        await waitFor('read parent title clears', () => display() === '');
        insert.run(delayed, null);
        await waitFor('delayed standalone thread is recovered', () => display() === 'Delayed');
        published.run(delayed, 'delayed-new');
        await waitFor('read delayed title clears', () => display() === '');

        insert.run(legacy, null);
        database.exec('ALTER TABLE threads DROP COLUMN attached_thread_parent_id');
        send(legacy, 'legacy-new');
        await waitFor('known thread in legacy schema still notifies', () => display() === 'Legacy');
        database.prepare('UPDATE threads SET archived = 1 WHERE id = ?').run(legacy);
        await waitFor('archiving clears the retained title', () => display() === '');
        send(legacy, 'archived-new');
        await waitFor('archived completions are discarded', () => fs.readdirSync(queue).length === 0);
        assert.equal(display(), '');
        assert.equal(playbackCheck('--should-skip', legacy, 'archived-new'), true);

        const queueState = new DatabaseSync(path.join(root, 'queue_1.sqlite'));
        try {
            send(parent, 'queue-delayed');
            await delay(2300);
            assert.equal(fs.readdirSync(queue).length, 1);
            assert.equal(display(), '');
            queueState.exec('CREATE TABLE queued_items(thread_id TEXT)');
            await waitFor('temporarily unavailable queue recovers', () => display() === 'Parent');
            database.prepare('UPDATE thread_read_receipts SET last_published_turn = ? WHERE thread_id = ?')
                .run('queue-delayed', parent);
            await waitFor('recovered notification clears when read', () => display() === '');
            assert.equal(playbackCheck('--should-skip', parent, 'queue-delayed'), true);
            const fade = mode => playbackCheck(mode, parent, 'queue-delayed', '-', true);
            assert.equal(fade('--should-stop'), '500');
            fs.writeFileSync(path.join(root, 'stop-on-read.txt'), '0');
            assert.equal(playbackCheck('--should-stop', parent, 'queue-delayed'), false);
            for (const setting of ['0', '500', '1000', 'continue']) {
                fs.writeFileSync(path.join(root, 'read-stop.txt'), setting);
                assert.equal(fade('--should-stop'), setting === 'continue' ? null : setting);
                assert.equal(fade('--should-skip'), '0');
            }
            queueState.prepare('INSERT INTO queued_items VALUES (?)').run(parent);
            assert.equal(fade('--should-stop'), '12');
            send(parent, 'intermediate');
            await waitFor('intermediate completion is consumed silently', () => fs.readdirSync(queue).length === 0);
            assert.equal(display(), '');
            queueState.exec('DELETE FROM queued_items');
        } finally { queueState.close(); }

        const goals = new DatabaseSync(path.join(root, 'goals_1.sqlite'));
        try {
            send(parent, 'goal-delayed', '请你回复后再继续。');
            await delay(2800);
            assert.equal(fs.readdirSync(queue).length, 1);
            assert.equal(display(), '');
            goals.exec('CREATE TABLE thread_goals(thread_id TEXT, goal_id TEXT, status TEXT, updated_at_ms INTEGER)');
            goals.prepare('INSERT INTO thread_goals VALUES (?, ?, ?, ?)').run(parent, 'goal-a', 'active', Date.now());
            await waitFor('Goal requiring human input recovers', () => display() === 'Parent');
            database.prepare('UPDATE thread_read_receipts SET last_published_turn = ? WHERE thread_id = ?')
                .run('goal-delayed', parent);
            await waitFor('Goal notification clears when read', () => display() === '');
            send(parent, 'goal-internal', '本轮检查通过。');
            await waitFor('active Goal intermediate is consumed silently', () => fs.readdirSync(queue).length === 0);
            assert.equal(display(), '');
            assert.equal(playbackCheck('--should-skip', parent, 'blocked-turn', 'goal-a'), true);
            goals.exec("UPDATE thread_goals SET status = 'blocked'");
            assert.equal(playbackCheck('--should-skip', parent, 'blocked-turn', 'goal-a'), false);
            goals.exec("UPDATE thread_goals SET status = 'complete'");
            assert.equal(playbackCheck('--should-stop', parent, 'blocked-turn', 'goal-a'), true);
        } finally { goals.close(); }

        const history = new DatabaseSync(path.join(root, 'thread_history_1.sqlite'));
        try {
            history.exec(`
                CREATE TABLE thread_turns(
                    thread_id TEXT, turn_id TEXT, root_turn_id TEXT, rollout_ordinal INTEGER, status TEXT,
                    completed_at INTEGER, first_user_item_id TEXT, final_agent_item_id TEXT
                );
                CREATE TABLE thread_items(thread_id TEXT, turn_id TEXT, item_id TEXT, item_type TEXT, item_json TEXT);
            `);
            const turn = 'watcher-recovered';
            history.prepare('INSERT INTO thread_turns VALUES (?, ?, ?, 1, ?, ?, ?, ?)')
                .run(delayed, turn, turn, 'completed', Math.floor(Date.now() / 1000) - 2, 'user-item', 'final-item');
            history.prepare('INSERT INTO thread_items VALUES (?, ?, ?, ?, ?)')
                .run(delayed, turn, 'final-item', 'agentMessage', JSON.stringify({ text: 'Recovered.' }));
            database.prepare('UPDATE thread_read_receipts SET first_unread_turn = ?, last_published_turn = ? WHERE thread_id = ?')
                .run(turn, turn, delayed);
            await waitFor('unread completion without a hook is recovered from Codex history', () => display() === 'Delayed');
            database.prepare('UPDATE thread_read_receipts SET first_unread_turn = NULL WHERE thread_id = ?').run(delayed);
            await waitFor('history-recovered notification clears when read', () => display() === '');
        } finally { history.close(); }
    } finally {
        database?.close();
        if (worker && worker.exitCode === null && worker.signalCode === null) {
            const exited = once(worker, 'exit');
            worker.kill();
            await exited;
        }
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
});
