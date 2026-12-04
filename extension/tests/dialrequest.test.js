// node --test extension/tests/dialrequest.test.js   (synthetic numbers only: +420 000 000 xxx)
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const dial = require('../src/dialrequest.js');
const hubspot = require('../src/adapters/hubspot.js');
const compass = require('../src/adapters/compass.js');

const NOW = 1800000000;
const ID = 'req-0001-abcd';
const base = { number: '+420 000 000 101', source: 'hubspot', requestId: ID, nowSeconds: NOW };

test('builds a minimal v1 URI with 120 s lifetime', () => {
  assert.equal(dial.buildDialRequestUri(base),
    'sefirah:dial?v=1&id=req-0001-abcd&n=%2B420000000101&src=hubspot&ts=1800000000&exp=1800000120');
});

test('cross-language fixture accepted by the C# parser (DialContextChecks)', () => {
  const uri = dial.buildDialRequestUri({
    ...base,
    crm: { portalId: '1234567', objectType: '0-1', objectId: '987654321' },
    name: 'Jan Novák',
    returnUrl: 'https://app-eu1.hubspot.com/contacts/1234567/record/0-1/987654321',
  });
  assert.equal(uri, 'sefirah:dial?v=1&id=req-0001-abcd&n=%2B420000000101&src=hubspot&ts=1800000000&exp=1800000120'
    + '&portal=1234567&type=0-1&oid=987654321&name=Jan%20Nov%C3%A1k'
    + '&ret=https%3A%2F%2Fapp-eu1.hubspot.com%2Fcontacts%2F1234567%2Frecord%2F0-1%2F987654321');
});

test('rejects USSD, unicode digits, extensions and lists', () => {
  for (const number of ['*#100#', '*123#', '١٢٣٤٥', '１２３４', '123;ext=1', '+420000000101,+420000000102', '12', '+44 (0) 20 7946 0123', 'call me']) {
    assert.equal(dial.buildDialRequestUri({ ...base, number }), null, number);
  }
});

test('rejects unknown source, bad id and bad clock', () => {
  assert.equal(dial.buildDialRequestUri({ ...base, source: 'zoominfo' }), null);
  assert.equal(dial.buildDialRequestUri({ ...base, source: 'Lusha' }), null);
  assert.equal(dial.buildDialRequestUri({ ...base, requestId: 'short' }), null);
  assert.equal(dial.buildDialRequestUri({ ...base, requestId: 'has space 123' }), null);
  assert.equal(dial.buildDialRequestUri({ ...base, nowSeconds: -1 }), null);
});

test('rejects malformed CRM identity', () => {
  for (const crm of [
    { portalId: '12a', objectType: '0-1', objectId: '1' },
    { portalId: '1', objectType: 'ticket', objectId: '1' },
    { portalId: '1', objectType: '0-1', objectId: '-1' },
    { objectType: '0-1', objectId: '1' },
  ]) assert.equal(dial.buildDialRequestUri({ ...base, crm }), null, JSON.stringify(crm));
  assert.equal(dial.buildDialRequestUri({ ...base, source: 'tel', crm: { portalId: '1', objectType: '0-1', objectId: '1' } }), null);
});

test('return URL allowlist is per source, https and default port only', () => {
  for (const returnUrl of ['http://app.hubspot.com/x', 'https://evil.example/x', 'https://app.hubspot.com.evil.example/x',
    'https://user@app.hubspot.com/x', 'https://app.hubspot.com:8443/x', 'javascript:alert(1)', 'https://compass.basetools.cz/clients/1']) {
    assert.equal(dial.buildDialRequestUri({ ...base, returnUrl }), null, returnUrl);
  }
  assert.ok(dial.buildDialRequestUri({ ...base, source: 'compass', crm: { portalId: null, objectType: 'client', objectId: '1' }, returnUrl: 'https://compass.basetools.cz/clients/1' }));
});

test('display name with bidi override or control chars is rejected', () => {
  assert.equal(dial.buildDialRequestUri({ ...base, name: 'Jan‮evil' }), null);
  assert.equal(dial.buildDialRequestUri({ ...base, name: 'Jan\nNovak' }), null);
  assert.equal(dial.buildDialRequestUri({ ...base, name: 'a'.repeat(81) }), null);
});

test('tel href parsing: single decode, no USSD, broken escapes rejected', () => {
  assert.equal(dial.numberFromTelHref('tel:+420%20000%20000%20101'), '+420000000101');
  assert.equal(dial.numberFromTelHref('TEL:+420000000101'), '+420000000101');
  for (const href of ['tel:*123%23', 'tel:123%ZZ', 'tel:%252B420000000101', 'tel:123;ext=1', 'tel:123?x=1', 'sms:123', 'tel:%D9%A3%D9%A4%D9%A5']) {
    assert.equal(dial.numberFromTelHref(href), null, href);
  }
});

test('background accepts messages only from allowlisted CRM tabs with matching source', () => {
  const msg = { type: 'sefirah-dial', number: '+420000000101', source: 'hubspot', crm: null, returnUrl: null };
  assert.ok(dial.uriFromMessage(msg, 'https://app.hubspot.com/contacts/1/record/0-1/2', NOW, ID));
  assert.equal(dial.uriFromMessage(msg, 'https://evil.example/', NOW, ID), null);
  assert.equal(dial.uriFromMessage(msg, 'http://app.hubspot.com/', NOW, ID), null);
  assert.equal(dial.uriFromMessage({ ...msg, source: 'compass' }, 'https://app.hubspot.com/', NOW, ID), null);
  assert.equal(dial.uriFromMessage({ ...msg, type: 'other' }, 'https://app.hubspot.com/', NOW, ID), null);
});

test('HubSpot adapter reads identity from record URLs only', () => {
  assert.deepEqual(hubspot.contextFromUrl('https://app-eu1.hubspot.com/contacts/1234567/record/0-1/987654321?tab=x#y'), {
    source: 'hubspot',
    crm: { portalId: '1234567', objectType: '0-1', objectId: '987654321' },
    returnUrl: 'https://app-eu1.hubspot.com/contacts/1234567/record/0-1/987654321',
  });
  assert.equal(hubspot.contextFromUrl('https://app.hubspot.com/contacts/1234567/contact/55').crm.objectType, 'contact');
  for (const href of ['https://evil.example/contacts/1/record/0-1/2', 'https://app.hubspot.com/contacts/abc/record/0-1/2',
    'https://app.hubspot.com/contacts/1/record/2-99/2', 'https://app.hubspot.com/reports/1', 'not a url']) {
    assert.equal(hubspot.contextFromUrl(href), null, href);
  }
});

test('Compass adapter: client page gives identity, other pages number only', () => {
  assert.deepEqual(compass.contextFromUrl('https://compass.basetools.cz/clients/4521'), {
    source: 'compass', crm: { portalId: null, objectType: 'client', objectId: '4521' }, returnUrl: 'https://compass.basetools.cz/clients/4521',
  });
  assert.deepEqual(compass.contextFromUrl('https://compass.basetools.cz/today'), { source: 'compass', crm: null, returnUrl: null });
  assert.equal(compass.contextFromUrl('https://evil.example/clients/1'), null);
});
