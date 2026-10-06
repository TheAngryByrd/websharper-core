import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const [outputDirectory, expectedMessage, expectedEntry] = process.argv.slice(2);
const graph = JSON.parse(await readFile(path.join(outputDirectory, 'bundle/modules/asset-graph.json'), 'utf8'));
const entryPath = path.resolve(outputDirectory, graph.entryModulePath);
const entryText = await readFile(entryPath, 'utf8');
const importedSpecifiers = [...entryText.matchAll(/import\s+["']([^"']+)["']\s*;?/g)]
    .map(match => match[1]);
const importedPaths = importedSpecifiers.map(specifier => fileURLToPath(new URL(specifier, pathToFileURL(entryPath))));
assert.deepEqual(importedPaths, graph.orderedEntryModules.map(entry => path.resolve(outputDirectory, entry)),
    'The stable entry module must import the descriptor modules in order.');
assert.match(graph.orderedEntryModules[0], /\.init\.js$/);
assert.match(graph.orderedEntryModules.at(-1), /\$EntryPoint\.js$/);
assert.ok(!importedPaths.includes(path.resolve(outputDirectory, graph.headerJavaScriptPath)),
    'The entry module must not defer header JavaScript.');

const runtimePath = path.join(outputDirectory, graph.root, 'Scripts/WebSharper/WebSharper.Core.JavaScript/Runtime.js');
const { default: Runtime } = await import(pathToFileURL(runtimePath).href);
Runtime.ScriptBasePath = '/not-initialized/';
let observedEntries = 0;
globalThis.perTypeObserve = (message, entry) => {
    assert.equal(Runtime.ScriptBasePath, '/prototype/scripts/', 'Runtime initialization must precede entry behavior.');
    assert.equal(message, expectedMessage, 'The entry point must read the current library value.');
    assert.equal(entry, expectedEntry, 'The current entry body must execute.');
    observedEntries++;
};
await import(pathToFileURL(entryPath).href);
assert.equal(observedEntries, 1, 'The stable entry module must invoke the selected entry point exactly once.');
