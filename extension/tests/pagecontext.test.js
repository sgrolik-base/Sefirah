// F14: Lusha/Apollo page context. Synthetic HTML fixtures only (invented people, +420 000 000 xxx numbers).
// The fixtures encode ASSUMED selectors; they prove the rules (read only what is revealed, never click, never guess),
// not that the selectors match the real app.apollo.io / dashboard.lusha.com pages.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { parseHTML } = require('./helpers/minidom.js');
const dial = require('../src/dialrequest.js');
const page = require('../src/pagecontext.js');
const apollo = require('../src/adapters/apollo.js');
const lusha = require('../src/adapters/lusha.js');

const NOW = 1800000000;
const ID = 'req-0001-abcd';
const fixture = (name) => parseHTML(fs.readFileSync(path.join(__dirname, 'fixtures', name), 'utf8'));
const summary = (result) => result.entries.map((e) => [e.number, e.context.name, e.context.title, e.context.company]);

test('Apollo profile: only revealed numbers, visible fields, deduplicated', () => {
  const doc = fixture('apollo-person.html');
  const result = apollo.scan(doc);
  assert.equal(result.status, 'ok');
  assert.deepEqual(summary(result), [
    ['+420000000101', 'Jana Testová', 'Vedoucí nákupu', 'Ukázka s.r.o.'],
    ['+420000000102', 'Jana Testová', 'Vedoucí nákupu', 'Ukázka s.r.o.'],
  ]);
});

test('masked, blurred, partial and reveal-button numbers are ignored', () => {
  const numbers = apollo.scan(fixture('apollo-person.html')).entries.map((e) => e.number);
  for (const hidden of ['+420000000199', '+420000000197', '+420604', '+420000000198', '+420000000196']) {
    assert.ok(!numbers.includes(hidden), hidden);
  }
  const lushaNumbers = lusha.scan(fixture('lusha-contact.html')).entries.map((e) => e.number);
  assert.ok(!lushaNumbers.includes('+420000000122'), 'masked Lusha number');
});

test('Apollo list: fields come only from the same row, never from a neighbour', () => {
  const result = apollo.scan(fixture('apollo-list.html'));
  assert.deepEqual(summary(result), [
    ['+420000000111', 'Petr Příklad', 'CEO', 'Vzor a.s.'],
    ['+420000000113', null, null, null],
    ['+420000000114', null, null, null],
  ]);
});

test('Lusha dashboard: visible fields, missing fields stay null, e-mail is not collected', () => {
  const result = lusha.scan(fixture('lusha-contact.html'));
  assert.equal(result.status, 'ok');
  assert.deepEqual(summary(result), [
    ['+420000000121', 'Jana Testová', 'Obchodní ředitelka', 'Ukázka s.r.o.'],
    ['+420000000123', null, null, null],
  ]);
  for (const entry of result.entries) assert.deepEqual(Object.keys(entry.context).sort(), ['company', 'name', 'source', 'title', 'verified']);
});

test('cross-origin iframe panel is reported as unavailable, nothing is guessed', () => {
  const result = lusha.scan(fixture('lusha-iframe.html'));
  assert.deepEqual(result, { status: 'unavailable', reason: 'iframe', entries: [] });
  assert.equal(page.statusText(result, lusha.label), 'Sefirah · Lusha: nedostupné');
});

test('same-origin panel iframe is read like the page', () => {
  const doc = fixture('lusha-iframe.html');
  doc.querySelector('iframe').contentDocument = fixture('lusha-contact.html');
  assert.equal(lusha.scan(doc).entries[0].number, '+420000000121');
});

test('no revealed number: unavailable (not found)', () => {
  const result = lusha.scan(fixture('lusha-empty.html'));
  assert.deepEqual(result, { status: 'unavailable', reason: 'not-found', entries: [] });
  assert.equal(page.statusText(result, lusha.label), 'Sefirah · Lusha: nedostupné');
  assert.equal(page.statusText(apollo.scan(fixture('apollo-person.html')), apollo.label), 'Sefirah · Apollo: 2 čísla ze stránky (neověřeno)');
});

test('scanning never clicks, focuses, dispatches events or changes the page', () => {
  for (const [adapter, name] of [[apollo, 'apollo-person.html'], [apollo, 'apollo-list.html'], [lusha, 'lusha-contact.html'], [lusha, 'lusha-iframe.html'], [lusha, 'lusha-empty.html']]) {
    const doc = fixture(name);
    adapter.scan(doc);
    assert.deepEqual(doc.interactions, [], name);
    assert.deepEqual(doc.mutations, [], name);
  }
});

test('page-context code has no auto-click, network or vendor API calls', () => {
  for (const file of ['src/pagecontext.js', 'src/adapters/apollo.js', 'src/adapters/lusha.js', 'src/content.js', 'src/background.js', 'src/options.js']) {
    const source = fs.readFileSync(path.join(__dirname, '..', file), 'utf8');
    for (const forbidden of [/\.click\(/, /dispatchEvent\(/, /\bfetch\(/, /XMLHttpRequest/, /sendBeacon/, /WebSocket/, /api\.apollo\.io/i, /api\.lusha\.com/i, /\.submit\(/]) {
      assert.ok(!forbidden.test(source), file + ' ' + forbidden);
    }
  }
});

test('context is always marked unverified', () => {
  for (const entry of [...apollo.scan(fixture('apollo-person.html')).entries, ...lusha.scan(fixture('lusha-contact.html')).entries]) {
    assert.equal(entry.context.verified, false);
    assert.match(page.labelFor(entry.context), /neověřeno/);
  }
  const [missing] = apollo.scan(fixture('apollo-list.html')).entries.slice(1);
  assert.equal(page.labelFor(missing.context), 'Apollo (ze stránky, neověřeno): jméno nedostupné · pozice nedostupná · firma nedostupná');
});

test('dial message carries number, source and page name only; no CRM identity or return URL', () => {
  const [entry] = lusha.scan(fixture('lusha-contact.html')).entries;
  const message = page.dialMessageFor(entry);
  assert.deepEqual(message, { type: 'sefirah-dial', number: '+420000000121', source: 'lusha', crm: null, returnUrl: null, name: 'Jana Testová' });
  assert.equal(dial.uriFromMessage(message, 'https://dashboard.lusha.com/contacts', NOW, ID, { pageContextEnabled: true }),
    'sefirah:dial?v=1&id=req-0001-abcd&n=%2B420000000121&src=lusha&ts=1800000000&exp=1800000120&name=Jana%20Testov%C3%A1');
  const tooLong = page.dialMessageFor({ ...entry, context: { ...entry.context, name: 'a'.repeat(81) } });
  assert.equal(tooLong.name, null, 'invalid name is dropped, the number still dials');
  assert.equal(page.dialMessageFor({ ...entry, context: { ...entry.context, name: 'Jan‮evil' } }).name, null);
});

test('Apollo fixture URI is the one the C# parser accepts (DialContextChecks)', () => {
  const message = { type: 'sefirah-dial', number: '+420000000101', source: 'apollo', crm: null, returnUrl: null, name: 'Jana Testová' };
  assert.equal(dial.uriFromMessage(message, 'https://app.apollo.io/#/people/0001', NOW, ID, { pageContextEnabled: true }),
    'sefirah:dial?v=1&id=req-0001-abcd&n=%2B420000000101&src=apollo&ts=1800000000&exp=1800000120&name=Jana%20Testov%C3%A1');
});

test('background: page-context messages only when enabled, from the matching host, without identity or return URL', () => {
  const msg = { type: 'sefirah-dial', number: '+420000000101', source: 'apollo', crm: null, returnUrl: null, name: null };
  const on = { pageContextEnabled: true };
  assert.equal(dial.uriFromMessage(msg, 'https://app.apollo.io/', NOW, ID), null, 'off by default');
  assert.equal(dial.uriFromMessage(msg, 'https://app.apollo.io/', NOW, ID, { pageContextEnabled: 'yes' }), null);
  assert.ok(dial.uriFromMessage(msg, 'https://app.apollo.io/', NOW, ID, on));
  assert.equal(dial.uriFromMessage(msg, 'https://dashboard.lusha.com/', NOW, ID, on), null, 'source must match host');
  assert.equal(dial.uriFromMessage(msg, 'https://evil.example/', NOW, ID, on), null);
  assert.equal(dial.uriFromMessage(msg, 'http://app.apollo.io/', NOW, ID, on), null);
  assert.equal(dial.uriFromMessage(msg, 'https://www.linkedin.com/in/x', NOW, ID, on), null);
  assert.equal(dial.uriFromMessage({ ...msg, crm: { portalId: null, objectType: 'client', objectId: '1' } }, 'https://app.apollo.io/', NOW, ID, on), null);
  assert.equal(dial.uriFromMessage({ ...msg, returnUrl: 'https://app.apollo.io/' }, 'https://app.apollo.io/', NOW, ID, on), null);
  assert.equal(dial.uriFromMessage({ ...msg, source: 'hubspot' }, 'https://app.apollo.io/', NOW, ID, on), null);
  const hub = { type: 'sefirah-dial', number: '+420000000101', source: 'hubspot', crm: null, returnUrl: null };
  assert.ok(dial.uriFromMessage(hub, 'https://app.hubspot.com/', NOW, ID), 'existing CRM sources unaffected by the switch');
});

test('adapters recognise only their own https host', () => {
  assert.deepEqual(apollo.contextFromUrl('https://app.apollo.io/#/people/0001'), { source: 'apollo', crm: null, returnUrl: null });
  assert.deepEqual(lusha.contextFromUrl('https://dashboard.lusha.com/prospecting'), { source: 'lusha', crm: null, returnUrl: null });
  for (const href of ['http://app.apollo.io/', 'https://app.apollo.io.evil.example/', 'https://www.linkedin.com/in/x', 'not a url']) {
    assert.equal(apollo.contextFromUrl(href), null, href);
    assert.equal(lusha.contextFromUrl(href), null, href);
  }
});

test('manifest: Lusha/Apollo hosts are optional only, nothing broader, feature scripts registered at runtime', () => {
  const manifest = JSON.parse(fs.readFileSync(path.join(__dirname, '..', 'manifest.json'), 'utf8'));
  assert.deepEqual(manifest.host_permissions, ['https://app.hubspot.com/*', 'https://app-eu1.hubspot.com/*']);
  assert.deepEqual(manifest.optional_host_permissions, ['https://app.apollo.io/*', 'https://dashboard.lusha.com/*']);
  assert.deepEqual(manifest.optional_host_permissions, dial.PAGE_CONTEXT_ORIGINS);
  assert.deepEqual([...manifest.permissions].sort(), ['scripting', 'storage']);
  const text = JSON.stringify(manifest);
  for (const broad of ['<all_urls>', 'linkedin', '*://*/', 'https://*/', 'api.apollo.io', 'api.lusha.com']) assert.ok(!text.includes(broad), broad);
  for (const cs of manifest.content_scripts) for (const m of cs.matches) assert.ok(!/apollo|lusha/.test(m), m);
  assert.ok(fs.existsSync(path.join(__dirname, '..', manifest.options_ui.page)));
  for (const script of dial.pageContextContentScripts()) {
    assert.ok(script.matches.every((m) => dial.PAGE_CONTEXT_ORIGINS.includes(m)), script.id);
    for (const js of script.js) assert.ok(fs.existsSync(path.join(__dirname, '..', js)), js);
  }
});

// Computed style exists only in a browser; these tests give the mini DOM a fake one, driven by data-test-* attributes.
function withFakeStyle(doc) {
  doc.defaultView = {
    getComputedStyle: (el) => ({
      filter: el.getAttribute('data-test-filter') || 'none',
      visibility: 'visible',
      display: el.getAttribute('data-test-display') || 'block',
      color: el.getAttribute('data-test-color') || 'rgb(0, 0, 0)',
    }),
  };
  return doc;
}
const deep = (attrs) => '<div data-testid="person-profile"' + attrs + '><h1 data-testid="person-name">Jana Testová</h1>'
  + '<div><div><div><div><div><div><div><div><span data-testid="phone-number">+420 000 000 101</span></div></div></div></div></div></div></div></div></div>';
const phoneIn = (doc) => doc.querySelector('[data-testid="phone-number"]');

test('blur or display:none on a far ancestor (8+ levels up) hides the number', () => {
  assert.equal(apollo.scan(withFakeStyle(parseHTML(deep('')))).entries.length, 1, 'control: visible');
  assert.equal(apollo.scan(withFakeStyle(parseHTML(deep(' data-test-filter="blur(6px)"')))).status, 'unavailable');
  assert.equal(apollo.scan(withFakeStyle(parseHTML('<main data-test-filter="blur(4px)">' + deep('') + '</main>'))).status, 'unavailable');
  assert.equal(apollo.scan(withFakeStyle(parseHTML(deep(' data-test-display="none"')))).status, 'unavailable');
});

test('transparent text, opacity 0 (checkVisibility) and zero-size numbers are not revealed', () => {
  for (const color of ['transparent', 'rgba(0, 0, 0, 0)', 'rgba(0,0,0,0.0)']) {
    const doc = withFakeStyle(parseHTML(deep('')));
    phoneIn(doc).attrs['data-test-color'] = color;
    assert.equal(apollo.scan(doc).status, 'unavailable', color);
  }
  const hidden = parseHTML(deep(''));
  let options = null;
  phoneIn(hidden).checkVisibility = (o) => { options = o; return false; };
  assert.equal(apollo.scan(hidden).status, 'unavailable');
  assert.deepEqual(options, { opacityProperty: true, visibilityProperty: true });
  const empty = parseHTML(deep(''));
  phoneIn(empty).getClientRects = () => [];
  assert.equal(apollo.scan(empty).status, 'unavailable');
  const shown = parseHTML(deep(''));
  Object.assign(phoneIn(shown), { checkVisibility: () => true, getClientRects: () => [{}] });
  assert.equal(apollo.scan(shown).entries.length, 1);
});

test('reused SPA node: the click sends nothing if the element now shows another person or number', () => {
  const doc = fixture('apollo-list.html');
  const [before] = apollo.scan(doc).entries;
  const shown = page.buttonTitleFor(before);
  assert.equal(shown, 'Volat +420000000111 přes Sefirah\nApollo (ze stránky, neověřeno): Petr Příklad · CEO · Vzor a.s.');
  assert.deepEqual(page.dialMessageIfShown(before, shown), page.dialMessageFor(before));
  // The list re-renders into the same nodes: same phone element, another person in the row.
  doc.querySelector('[data-testid="person-name"]').childNodes[0].text = 'Jiná Osoba';
  const fresh = apollo.scan(doc).entries.find((e) => e.element === before.element);
  assert.equal(fresh.number, before.number);
  assert.equal(page.dialMessageIfShown(fresh, shown), null, 'other name: nothing is sent');
  assert.equal(page.dialMessageIfShown(undefined, shown), null, 'number no longer revealed: nothing is sent');
  assert.equal(page.dialMessageIfShown(fresh, page.buttonTitleFor(fresh)).name, 'Jiná Osoba', 'after the tooltip refresh it dials');
  assert.equal(page.dialMessageIfShown({ ...fresh, number: '+420000000999' }, page.buttonTitleFor(fresh)), null, 'other number');
});
