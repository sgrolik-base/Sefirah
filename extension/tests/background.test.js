// F14 background gate: loads src/background.js in a vm with a stubbed `chrome` (no browser, no network).
// Synthetic numbers only (+420 000 000 xxx).
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const SRC = path.join(__dirname, '..', 'src');
const APOLLO_TAB = { tab: { id: 7 }, url: 'https://app.apollo.io/#/people/0001' };
const MESSAGE = { type: 'sefirah-dial', number: '+420000000101', source: 'apollo', crm: null, returnUrl: null, name: 'Jana Testová' };

function event() {
  const listeners = [];
  return { addListener: (fn) => listeners.push(fn), fire: (...args) => listeners.map((fn) => fn(...args)) };
}

/** A fake extension runtime: stored flag, granted origins, registered content scripts, tab navigations. */
function loadBackground({ flag, granted }) {
  const state = { stored: flag === undefined ? {} : { pageContextEnabled: flag }, granted: new Set(granted), scripts: new Map(), navigations: [] };
  const chrome = {
    runtime: { id: 'sefirah-ext', onInstalled: event(), onStartup: event(), onMessage: event() },
    permissions: {
      onAdded: event(),
      onRemoved: event(),
      contains: async ({ origins }) => origins.every((o) => state.granted.has(o)),
    },
    storage: { onChanged: event(), local: { get: async (k) => (k in state.stored ? { [k]: state.stored[k] } : {}) } },
    scripting: {
      getRegisteredContentScripts: async ({ ids }) => [...state.scripts.values()].filter((s) => ids.includes(s.id)),
      unregisterContentScripts: async ({ ids }) => { for (const id of ids) state.scripts.delete(id); },
      registerContentScripts: async (scripts) => {
        for (const s of scripts) {
          if (state.scripts.has(s.id)) throw new Error('duplicate script id ' + s.id);
          state.scripts.set(s.id, s);
        }
      },
    },
    tabs: { update: (id, props) => state.navigations.push([id, props.url]) },
  };
  const context = vm.createContext({ chrome, URL, URLSearchParams, crypto: { randomUUID: () => 'req-0001-abcd' }, Date, Math });
  context.globalThis = context;
  context.importScripts = (file) => vm.runInContext(fs.readFileSync(path.join(SRC, file), 'utf8'), context);
  vm.runInContext(fs.readFileSync(path.join(SRC, 'background.js'), 'utf8'), context);
  const settle = () => new Promise((resolve) => setTimeout(resolve, 20));
  return { chrome, state, settle };
}

const ORIGINS = ['https://app.apollo.io/*', 'https://dashboard.lusha.com/*'];

test('flag off: no scripts registered, page-context message rejected', async () => {
  const { chrome, state, settle } = loadBackground({ flag: false, granted: ORIGINS });
  chrome.runtime.onStartup.fire();
  chrome.runtime.onMessage.fire(MESSAGE, { ...APOLLO_TAB, id: 'sefirah-ext' });
  await settle();
  assert.equal(state.scripts.size, 0);
  assert.deepEqual(state.navigations, []);
});

test('flag set to a non-boolean truthy value counts as off', async () => {
  const { chrome, state, settle } = loadBackground({ flag: 'true', granted: ORIGINS });
  chrome.runtime.onStartup.fire();
  chrome.runtime.onMessage.fire(MESSAGE, { ...APOLLO_TAB, id: 'sefirah-ext' });
  await settle();
  assert.equal(state.scripts.size, 0);
  assert.deepEqual(state.navigations, []);
});

test('flag on without the host permission: still off', async () => {
  const { chrome, state, settle } = loadBackground({ flag: true, granted: ['https://app.apollo.io/*'] });
  chrome.runtime.onStartup.fire();
  chrome.runtime.onMessage.fire(MESSAGE, { ...APOLLO_TAB, id: 'sefirah-ext' });
  await settle();
  assert.equal(state.scripts.size, 0);
  assert.deepEqual(state.navigations, []);
});

test('flag on with permission: scripts registered once, message dialed; permission removal unregisters', async () => {
  const { chrome, state, settle } = loadBackground({ flag: true, granted: ORIGINS });
  // Install + permission + option change at once must not register the same ids twice (serialised sync).
  chrome.runtime.onInstalled.fire();
  chrome.permissions.onAdded.fire({ origins: ORIGINS });
  chrome.storage.onChanged.fire({ pageContextEnabled: { newValue: true } }, 'local');
  await settle();
  assert.deepEqual([...state.scripts.keys()].sort(), ['sefirah-page-context-apollo', 'sefirah-page-context-lusha']);

  chrome.runtime.onMessage.fire(MESSAGE, { ...APOLLO_TAB, id: 'sefirah-ext' });
  chrome.runtime.onMessage.fire(MESSAGE, { ...APOLLO_TAB, id: 'other-extension' });
  chrome.runtime.onMessage.fire(MESSAGE, { url: APOLLO_TAB.url, id: 'sefirah-ext' });
  await settle();
  assert.equal(state.navigations.length, 1, 'only from a tab of this extension');
  assert.equal(state.navigations[0][0], 7);
  assert.match(state.navigations[0][1], /^sefirah:dial\?v=1&id=req-0001-abcd&n=%2B420000000101&src=apollo&/);

  state.granted.delete('https://dashboard.lusha.com/*');
  chrome.permissions.onRemoved.fire({ origins: ['https://dashboard.lusha.com/*'] });
  await settle();
  assert.equal(state.scripts.size, 0, 'permission removed: all page-context scripts unregistered');
  chrome.runtime.onMessage.fire(MESSAGE, { ...APOLLO_TAB, id: 'sefirah-ext' });
  await settle();
  assert.equal(state.navigations.length, 1, 'and messages are rejected again');
});

test('turning the option off unregisters the scripts', async () => {
  const { chrome, state, settle } = loadBackground({ flag: true, granted: ORIGINS });
  chrome.runtime.onStartup.fire();
  await settle();
  assert.equal(state.scripts.size, 2);
  state.stored.pageContextEnabled = false;
  chrome.storage.onChanged.fire({ pageContextEnabled: { newValue: false } }, 'local');
  chrome.storage.onChanged.fire({ unrelated: { newValue: 1 } }, 'local');
  await settle();
  assert.equal(state.scripts.size, 0);
});
