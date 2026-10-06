import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

await import(pathToFileURL(process.argv[2]).href);
assert.deepEqual(globalThis.stubPathEvents, ['init', 'entry'],
    'The generated stub must execute initialization before the selected entry module.');
