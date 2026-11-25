const assert = require('node:assert/strict');
const { test } = require('node:test');
const { planConfig } = require('../codex-notify-config.cjs');

const node = 'C:\\Program Files\\nodejs\\node.exe';
const notifier = 'C:\\project\\SessionBell\\dist\\runtime\\notify.cjs';
const index = 'C:\\Users\\test\\.codex\\session_index.jsonl';
const prefix = [node, notifier, index].map(arg => JSON.stringify(arg)).join(', ');
const plan = source => planConfig(source, node, notifier, index);

test('inserts a top-level hook and preserves the BOM, newlines and table contents', () => {
    const content = '\uFEFF# user settings\r\n[profiles.work]\r\nnotify = ["profile-only"]\r\n';
    const { updated } = plan(content);
    assert.equal(updated, '\uFEFFnotify = [' + prefix + ']\r\n' + content.slice(1));
    assert.deepEqual(plan(updated), { installed: notifier });
});

test('prepends the hook to an existing command without rewriting its arguments or comments', () => {
    const content = [
        'description = """', 'notify = ["inside a string"]', '"""',
        String.raw`"n\u006ftify" = [ # keep this`, String.raw`  'C:\Tools\old hook.exe',`,
        '  "--flag", # keep this too', '] # end', '[features]', 'example = true', '',
    ].join('\n');
    const { updated } = plan(content);
    assert.equal(updated, content.replace(' = [ # keep', ' = [' + prefix + ',  # keep'));
    assert.deepEqual(plan(updated), { installed: notifier });
});

test('recognizes a SessionBell hook already chained through Codex Desktop', () => {
    const wrapped = ['desktop-wrapper.exe', '--previous-notify', JSON.stringify([node, notifier, index, 'other-hook.exe'])];
    assert.deepEqual(plan('notify = ' + JSON.stringify(wrapped) + '\n'), { installed: notifier });
    assert.equal(plan('notify = [ # empty\n]\n').updated, 'notify = [' + prefix + ' # empty\n]\n');
});

test('rejects ambiguous or incompatible notification configurations before editing them', () => {
    for (const content of ['notify = true', '[notify]\ncommand = "x"', 'notify.extra = "x"', 'notify = [""]', 'notify = ["x"\n']) {
        assert.throws(() => plan(content));
    }
});
