const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');
const { DatabaseSync } = require('node:sqlite');
const { test } = require('node:test');
const { setTimeout: delay } = require('node:timers/promises');

test('a restarted worker recovers recent missed completions without repeating handled ones', { skip: process.platform !== 'win32' }, async () => {
    const repository = path.join(__dirname, '..');
    const dist = path.join(repository, 'dist');
    fs.mkdirSync(dist, { recursive: true });
    const root = fs.mkdtempSync(path.join(dist, 'recovery-test-'));
    const script = path.join(root, 'notify.cjs');
    const index = path.join(root, 'session_index.jsonl');
    const unread = path.join(root, 'unread');
    const queue = path.join(root, 'queue');
    const [first, second, old, migrated, blocked] = [1, 2, 3, 4, 5].map(n => '00000000-0000-0000-0000-00000000000' + n);
    const env = { ...process.env, CODEX_HOME: root };
    const state = new DatabaseSync(path.join(root, 'state_1.sqlite'));
    const history = new DatabaseSync(path.join(root, 'thread_history_1.sqlite'));
    const goals = new DatabaseSync(path.join(root, 'goals_1.sqlite'));
    let worker;

    function start() {
        worker = spawn(process.execPath, ['--no-warnings', script, '--worker'], { env, windowsHide: true, stdio: 'ignore' });
    }

    async function stop() {
        if (!worker || worker.exitCode !== null || worker.signalCode !== null) return;
        const exited = once(worker, 'exit');
        worker.kill();
        await exited;
    }

    function notices() {
        if (!fs.existsSync(unread)) return [];
        return fs.readdirSync(unread).filter(name => name.endsWith('.json')).map(name => ({
            name, title: JSON.parse(fs.readFileSync(path.join(unread, name), 'utf8')).title,
        }));
    }

    async function waitFor(label, predicate) {
        for (let attempt = 0; attempt < 90; attempt++) {
            if (predicate()) return;
            await delay(100);
        }
        assert.fail(label);
    }

    try {
        fs.copyFileSync(path.join(repository, 'notify.cjs'), script);
        fs.writeFileSync(path.join(root, 'volume.txt'), '0');
        fs.writeFileSync(index, [[first, 'First'], [second, 'Recovered'], [old, 'Old'], [migrated, 'Migrated'], [blocked, 'Goal']].map(([id, thread_name]) =>
            JSON.stringify({ id, thread_name })).join('\n'));
        state.exec('CREATE TABLE threads(id TEXT, name TEXT, archived INT, attached_thread_parent_id TEXT); CREATE TABLE thread_read_receipts(thread_id TEXT, first_unread_turn TEXT, last_published_turn TEXT)');
        const insert = state.prepare('INSERT INTO threads VALUES (?, NULL, 0, NULL)');
        for (const id of [first, second, old, migrated, blocked]) insert.run(id);
        history.exec(`
            CREATE TABLE thread_turns(thread_id TEXT, turn_id TEXT, root_turn_id TEXT, rollout_ordinal INT,
                status TEXT, completed_at INT, first_user_item_id TEXT, final_agent_item_id TEXT);
            CREATE TABLE thread_items(thread_id TEXT, turn_id TEXT, item_id TEXT, item_type TEXT, item_json TEXT);
        `);

        goals.exec('CREATE TABLE thread_goals (goal_id TEXT, thread_id TEXT, status TEXT, updated_at_ms INT)');
        function complete(thread, turn, age, status = 'completed') {
            const time = Math.floor(Date.now() / 1000) - age;
            history.prepare('INSERT INTO thread_turns VALUES (?, ?, ?, 1, ?, ?, ?, ?)').run(thread, turn, turn, status, time, 'user', 'final');
            history.prepare('INSERT INTO thread_items VALUES (?, ?, ?, ?, ?)').run(thread, turn, 'final', 'agentMessage', '{"text":"Done."}');
            state.prepare('INSERT INTO thread_read_receipts VALUES (?, ?, ?)').run(thread, turn, turn);
        }

        complete(first, 'turn-first', 2);
        complete(migrated, 'turn-migrated', 3);
        fs.mkdirSync(unread);
        const previousName = Date.now() + '-11111111-1111-1111-1111-111111111111.json';
        fs.writeFileSync(path.join(unread, previousName),
            JSON.stringify({ indexPath: index, threadId: migrated, turnId: 'turn-migrated', title: 'Migrated' }));
        start();
        await waitFor('initial completion was handled', () => notices().length === 2 && fs.readdirSync(queue).length === 0);
        const prior = notices().find(item => item.title === 'First');
        assert.equal(notices().find(item => item.title === 'Migrated').name, previousName);
        await stop();

        complete(second, 'turn-missed', 24);
        complete(old, 'turn-old', 150);
        complete(blocked, 'turn-goal', 21, 'interrupted');
        goals.prepare('INSERT INTO thread_goals VALUES (?, ?, ?, ?)').run('goal-1', blocked, 'blocked', Date.now() - 20_000);
        start();
        await waitFor('recent completion and blocked Goal were recovered after restart', () => notices().length === 4);
        await delay(1800);
        assert.deepEqual(notices().map(item => item.title).sort(), ['First', 'Goal', 'Migrated', 'Recovered']);
        assert.deepEqual(notices().find(item => item.title === 'First'), prior);
        assert.equal(notices().find(item => item.title === 'Migrated').name, previousName);
    } finally {
        await stop();
        state.close();
        history.close();
        goals.close();
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
});
