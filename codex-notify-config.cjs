const fs = require('node:fs');
const path = require('node:path');
const { createHash } = require('node:crypto');

const keyPattern = String.raw`(?:[A-Za-z0-9_-]+|"(?:\\.|[^"\\])*"|'[^']*')`;
const assignment = new RegExp(String.raw`^[ \t]*(${keyPattern})[ \t]*([.=])`);
const table = new RegExp(String.raw`^[ \t]*\[\[?[ \t]*(${keyPattern})[ \t]*[.\]]`);

function readString(token) {
    if (token.startsWith("'")) return token.slice(1, -1);
    // TOML also permits an eight-digit Unicode escape.
    const json = token.replace(/\\\\|\\U([0-9a-fA-F]{8})/g, (escape, code) =>
        code ? JSON.stringify(String.fromCodePoint(parseInt(code, 16))).slice(1, -1) : escape);
    return JSON.parse(json);
}

function readKey(token) {
    return /^[\"']/.test(token) ? readString(token) : token;
}

// Read whole statements so a value's multiline string cannot be mistaken for a key or table.
function* statements(source) {
    let start = source.startsWith('\uFEFF') ? 1 : 0;
    let depth = 0;
    let quote = '';
    let comment = false;
    for (let i = start; i <= source.length; i++) {
        const c = source[i];
        if (!comment && quote) {
            if (c === '\\' && quote[0] === '"') { i++; continue; }
            if (source.startsWith(quote, i)) {
                i += quote.length - 1;
                if (quote.length === 3) {
                    for (let extra = 0; extra < 2 && source[i + 1] === quote[0]; extra++) i++;
                }
                quote = '';
            }
            continue;
        }
        if (!comment) {
            if (c === '"' || c === "'") {
                quote = source.startsWith(c.repeat(3), i) ? c.repeat(3) : c;
                i += quote.length - 1;
            } else if (c === '#') comment = true;
            else if (c === '[' || c === '{') depth++;
            else if (c === ']' || c === '}') depth--;
            if (depth < 0) throw new Error('Unbalanced Codex configuration.');
        }
        if (c === '\n' || c === undefined) {
            comment = false;
            if (depth === 0) {
                yield { start, text: source.slice(start, i) };
                start = i + 1;
            }
        }
    }
    if (quote || depth) throw new Error('Incomplete Codex configuration.');
}

function readCommand(text) {
    const open = /^[ \t]*\[/.exec(text);
    if (!open) throw new Error('The top-level notify value must be an array of command arguments.');
    const command = [];
    const gap = /(?:\s|#[^\r\n]*)*/y;
    const value = /"(?:\\[^\r\n]|[^"\\\r\n])*"|'[^'\r\n]*'/y;
    let offset = open[0].length;
    const skip = () => { gap.lastIndex = offset; gap.exec(text); offset = gap.lastIndex; };
    for (;;) {
        skip();
        if (text[offset] === ']') break;
        value.lastIndex = offset;
        const token = value.exec(text);
        if (!token) throw new Error('The notify array must contain single-line string arguments.');
        command.push(readString(token[0]));
        offset = value.lastIndex;
        skip();
        if (text[offset] === ']') break;
        if (text[offset++] !== ',') throw new Error('Expected a comma in the notify array.');
    }
    if (!/^[ \t\r]*(?:#[^\r\n]*)?$/.test(text.slice(offset + 1))) throw new Error('Unexpected text after notify.');
    if (command.length && !command[0]) throw new Error('The existing notify executable is empty.');
    return { command, insertAt: open[0].length };
}

function samePath(left, right) {
    return typeof left === 'string' && path.win32.normalize(left).toLowerCase() === path.win32.normalize(right).toLowerCase();
}

function installedHook(command, notifier) {
    const nested = command.indexOf('--previous-notify');
    if (nested !== -1) {
        let previous;
        try { previous = JSON.parse(command[nested + 1]); } catch { return null; }
        if (Array.isArray(previous)) {
            const hook = installedHook(previous, notifier);
            if (hook) return hook;
        }
    }
    if (samePath(command[1], notifier)) return notifier;
    const candidate = command[1];
    if (typeof candidate !== 'string' || !path.isAbsolute(candidate) || path.basename(candidate).toLowerCase() !== 'notify.cjs') return null;
    try {
        return fs.readFileSync(candidate, 'utf8').includes('codex-session-voice-') ? candidate : null;
    } catch { return null; }
}

function planConfig(source, node, notifier, index) {
    let inTable = false;
    let existing;
    for (const statement of statements(source)) {
        if (/^[ \t]*\[/.test(statement.text)) {
            inTable = true;
            const header = table.exec(statement.text);
            if (header && readKey(header[1]) === 'notify') throw new Error('A notify table conflicts with the notification command.');
        }
        if (inTable) continue;
        const key = assignment.exec(statement.text);
        if (!key || readKey(key[1]) !== 'notify') continue;
        if (existing || key[2] !== '=') throw new Error('The top-level notify key is defined more than once or as a table.');
        const parsed = readCommand(statement.text.slice(key[0].length));
        existing = { ...parsed, position: statement.start + key[0].length + parsed.insertAt };
    }

    const installed = existing && installedHook(existing.command, notifier);
    if (installed) return { installed };
    const prefix = [node, notifier, index].map(arg => JSON.stringify(arg)).join(', ');
    if (existing) {
        const { position, command } = existing;
        return { updated: source.slice(0, position) + prefix + (command.length ? ', ' : '') + source.slice(position) };
    }
    const bom = source.startsWith('\uFEFF') ? 1 : 0;
    const newline = source.includes('\r\n') ? '\r\n' : '\n';
    return { updated: source.slice(0, bom) + 'notify = [' + prefix + ']' + newline + source.slice(bom) };
}

if (require.main === module) {
    try {
        const [config, staged, node, notifier, index] = process.argv.slice(2);
        const original = fs.existsSync(config) ? fs.readFileSync(config) : null;
        const source = original?.toString('utf8') || '';
        if (original && !Buffer.from(source).equals(original)) throw new Error('The Codex configuration is not valid UTF-8.');
        const plan = planConfig(source, node, notifier, index);
        if (plan.updated !== undefined) fs.writeFileSync(staged, plan.updated, { flag: 'wx' });
        console.log(JSON.stringify({ installed: plan.installed, hash: original && createHash('sha256').update(original).digest('hex') }));
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}

module.exports = { planConfig };
