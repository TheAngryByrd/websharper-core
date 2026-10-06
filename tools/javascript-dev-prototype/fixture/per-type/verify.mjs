import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const [directory, expected] = process.argv.slice(2);
const loaded = [];
globalThis.XMLHttpRequest = class {
  open(method, url, asynchronous) {
    assert.equal(method, 'GET');
    assert.equal(asynchronous, false);
    assert.ok(url.startsWith('/prototype/scripts/'));
    this.path = path.join(directory, 'modules/Scripts/WebSharper', url.slice('/prototype/scripts/'.length));
    loaded.push(url);
  }
  send() {
    this.responseText = readFileSync(this.path, 'utf8');
    this.status = 200;
  }
};
globalThis.document = {
  write() {},
  createElement() { return {}; },
  body: { appendChild() {} },
  head: { appendChild() {} },
};
const entries = JSON.parse(await fs.readFile(path.join(directory, 'entries.json'), 'utf8'));
assert.match(entries[0], /\.init\.js$/);
assert.match(entries.at(-1), /\$EntryPoint\.js$/);
for (const entry of entries) await import(pathToFileURL(path.join(directory, entry)).href);
await globalThis.perTypeResult;
assert.equal(globalThis.perTypeMessage, expected);
assert.equal(globalThis.perTypeBase, '/prototype/scripts/');
assert.equal(globalThis.requiredScript, 'required-script');
assert.deepEqual(loaded, ['/prototype/scripts/WebSharper.PerTypeProbe/fixture.js']);
