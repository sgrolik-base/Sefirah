// node --test "extension/tests/*.test.js"   (synthetic numbers only: +420 000 000 xxx)
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const dial = require('../src/dialrequest.js');

const base = { number: '+420 000 000 101', source: 'hubspot', requestId: 'req-0001-abcd', nowSeconds: 1800000000 };
const crm = { portalId: '1234567', objectType: '0-1', objectId: '987654321' };

test('double-click sends one request; a later click sends again', () => {
  let t = 1000;
  let sent = 0;
  const handler = dial.createClickHandler(() => { sent++; }, () => t);
  assert.equal(handler({ isTrusted: true }), true);
  t += 200;
  assert.equal(handler({ isTrusted: true }), false);
  t += 1000;
  assert.equal(handler({ isTrusted: true }), false);
  assert.equal(sent, 1);
  t += dial.CLICK_GUARD_MS;
  assert.equal(handler({ isTrusted: true }), true);
  assert.equal(sent, 2);
});

test('scripted (untrusted) clicks never send', () => {
  let sent = 0;
  const handler = dial.createClickHandler(() => { sent++; }, () => 0);
  assert.equal(handler({ isTrusted: false }), false);
  assert.equal(handler({}), false);
  assert.equal(handler(null), false);
  assert.equal(sent, 0);
});

test('return URL must be the record page of the same identity, without query or fragment', () => {
  assert.ok(dial.buildDialRequestUri({ ...base, crm, returnUrl: 'https://app.hubspot.com/contacts/1234567/record/0-1/987654321' }));
  assert.ok(dial.buildDialRequestUri({ ...base, crm: { portalId: '1', objectType: 'contact', objectId: '55' }, returnUrl: 'https://app.hubspot.com/contacts/1/contact/55' }));
  for (const returnUrl of [
    'https://app.hubspot.com/login?loginRedirectUrl=https://evil.example',
    'https://app.hubspot.com/contacts/1234567/record/0-1/987654321?x=1',
    'https://app.hubspot.com/contacts/1234567/record/0-1/987654321#x',
    'https://app.hubspot.com/contacts/1234567/record/0-1/111',
    'https://app.hubspot.com/contacts/1234567/record/0-2/987654321',
  ]) assert.equal(dial.buildDialRequestUri({ ...base, crm, returnUrl }), null, returnUrl);
  assert.equal(dial.buildDialRequestUri({ ...base, returnUrl: 'https://app.hubspot.com/contacts/1234567/record/0-1/987654321' }), null, 'no identity');
});
