import assert from 'node:assert/strict';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const [bundlePath, expected] = process.argv.slice(2);
await import(pathToFileURL(resolve(bundlePath)).href);

assert.equal(globalThis.prototypeMessage, expected, 'The bundle entry point must publish the current library value.');
