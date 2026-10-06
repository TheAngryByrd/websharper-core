import assert from 'node:assert/strict';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const [modulePath, expected] = process.argv.slice(2);
const { Message } = await import(pathToFileURL(resolve(modulePath)).href);

assert.equal(Message(), expected, 'The generated function must return the requested source value.');
