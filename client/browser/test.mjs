import assert from 'node:assert/strict';
import { navigationHost } from './domain.mjs';

const managed = ['portal.example.test', 'SEARCH.example.test'];
assert.equal(navigationHost('https://portal.example.test/home?password=synthetic', managed), 'portal.example.test');
assert.equal(navigationHost('https://search.example.test/search?q=synthetic', managed), 'search.example.test');
assert.equal(navigationHost('https://portal.example.test.example.net', managed), null);
assert.equal(navigationHost('https://user:pass@portal.example.test/', managed), null);
assert.equal(navigationHost('http://portal.example.test/', managed), null);
assert.equal(navigationHost('file:///test', managed), null);
assert.equal(navigationHost('malformed', managed), null);
