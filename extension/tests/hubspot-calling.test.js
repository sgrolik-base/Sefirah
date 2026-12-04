// F13 HubSpot calling widget logic with a mocked Calling Extensions SDK (synthetic numbers only: +420 000 000 xxx).
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const dial = require('../src/dialrequest.js');
const hc = require('../hubspot-calling/hubspot-calling.js');

const NOW_MS = 1800000000000;
const HOST = 'https://app-eu1.hubspot.com';

/** Records every call the widget makes on the SDK and exposes the event handlers HubSpot would call. */
class FakeSdk {
  constructor(options) {
    FakeSdk.last = this;
    this.options = options;
    this.calls = [];
    for (const m of ['initialized', 'outgoingCall', 'callAnswered', 'callEnded', 'callCompleted', 'sendError', 'userLoggedIn', 'userAvailable']) {
      this[m] = (payload) => { this.calls.push([m, payload]); };
    }
  }
  fire(name, data) { return this.options.eventHandlers[name](data); }
}

const dialEvent = (over = {}) => ({
  phoneNumber: '+420 000 000 101',
  countryCode: 'CZ',
  objectId: 987654321,
  objectType: 'CONTACT',
  calleeInfo: { calleeId: 987654321, calleeObjectTypeId: '0-1' },
  portalId: 1234567,
  ownerId: 1,
  origin: 'CLICK_TO_DIAL',
  startTimestamp: NOW_MS - 50,
  ...over,
});

let idCounter = 0;
function makeWidget(over = {}) {
  idCounter = 0;
  const views = [];
  const controller = hc.createWidgetController({
    Sdk: FakeSdk,
    enabled: true,
    embedderOrigin: HOST,
    now: () => NOW_MS,
    randomId: () => 'hs-req-' + String(++idCounter).padStart(4, '0'),
    render: (view) => views.push(view),
    ...over,
  });
  return { controller, sdk: FakeSdk.last, views };
}

function readyWidget(over = {}) {
  const w = makeWidget(over);
  w.sdk.fire('onReady', { portalId: 1234567, hostUrl: HOST });
  return w;
}

test('dial event -> the same sefirah:dial DialRequest v1 URI the extension builds', () => {
  const { controller, sdk } = readyWidget();
  const result = sdk.fire('onDialNumber', dialEvent());
  assert.equal(result.status, 'pending');
  const expected = dial.buildDialRequestUri({
    number: '+420 000 000 101', source: 'hubspot', requestId: 'hs-req-0001', nowSeconds: NOW_MS / 1000,
    crm: { portalId: '1234567', objectType: '0-1', objectId: '987654321' },
    returnUrl: 'https://app-eu1.hubspot.com/contacts/1234567/record/0-1/987654321',
  });
  assert.equal(result.uri, expected);
  assert.equal(result.uri, 'sefirah:dial?v=1&id=hs-req-0001&n=%2B420000000101&src=hubspot&ts=1800000000&exp=1800000120'
    + '&portal=1234567&type=0-1&oid=987654321'
    + '&ret=https%3A%2F%2Fapp-eu1.hubspot.com%2Fcontacts%2F1234567%2Frecord%2F0-1%2F987654321');
  assert.equal(controller.pending().uri, expected);
  // Receiving the event dials nothing and tells HubSpot nothing about a call.
  assert.deepEqual(sdk.calls.filter(([m]) => m !== 'initialized'), []);
});

test('company record maps to 0-2; unknown object type drops CRM identity but keeps the number', () => {
  const { sdk } = readyWidget();
  const company = sdk.fire('onDialNumber', dialEvent({ objectType: 'COMPANY', calleeInfo: { calleeObjectTypeId: '0-2' }, objectId: 55, startTimestamp: 1 }));
  assert.match(company.uri, /&type=0-2&oid=55&/);
  const odd = sdk.fire('onDialNumber', dialEvent({ objectType: 'TICKET', calleeInfo: { calleeObjectTypeId: '0-5' }, startTimestamp: 2 }));
  assert.equal(odd.status, 'pending');
  assert.doesNotMatch(odd.uri, /portal=|type=|oid=|ret=/);
});

test('CRM type and id come from one source; disagreeing objectId/calleeId drops the identity', () => {
  const { sdk } = readyWidget();
  let ts = 100;
  const fire = (over) => sdk.fire('onDialNumber', dialEvent({ startTimestamp: ts++, ...over }));
  // Review example: CONTACT 111 vs callee company 222 must not become company 111.
  for (const over of [
    { objectType: 'CONTACT', objectId: 111, calleeInfo: { calleeId: 222, calleeObjectTypeId: '0-2' } },
    { objectType: 'CONTACT', objectId: 111, calleeInfo: { calleeId: 111, calleeObjectTypeId: '0-2' } },
    { objectType: 'CONTACT', objectId: 111, calleeInfo: { calleeId: 222, calleeObjectTypeId: '0-1' } },
    { objectType: 'CONTACT', objectId: 111, calleeInfo: { calleeObjectTypeId: '0-2' } },
    { objectType: undefined, objectId: 111, calleeInfo: { calleeId: 222, calleeObjectTypeId: '0-2' } },
    { objectType: 'TICKET', objectId: 111, calleeInfo: { calleeId: 111, calleeObjectTypeId: '0-1' } },
  ]) {
    const r = fire(over);
    assert.equal(r.status, 'pending', JSON.stringify(over));
    assert.doesNotMatch(r.uri, /portal=|type=|oid=|ret=/, JSON.stringify(over));
  }
  // Callee pair alone is enough; string and number ids are the same id.
  const calleeOnly = fire({ objectType: undefined, objectId: undefined, calleeInfo: { calleeId: '222', calleeObjectTypeId: '0-2' } });
  assert.match(calleeOnly.uri, /&type=0-2&oid=222&/);
  const mixedForms = fire({ objectType: 'COMPANY', objectId: 333, calleeInfo: { calleeId: '333', calleeObjectTypeId: '0-2' } });
  assert.match(mixedForms.uri, /&type=0-2&oid=333&/);
});

test('hand-off after the request expired is refused and asks for a new Call click', () => {
  let now = NOW_MS;
  const { controller, sdk, views } = readyWidget({ now: () => now });
  sdk.fire('onDialNumber', dialEvent());
  now += dial.LIFETIME_SECONDS * 1000;
  assert.equal(controller.handOff(), null);
  assert.equal(controller.pending(), null);
  const view = views.at(-1);
  assert.equal(view.state, 'expired');
  assert.equal(view.uri, undefined);
  assert.match(view.message, /vypršel/);
  assert.deepEqual(sdk.calls.map(([m]) => m), ['initialized']);
  // Just before expiry the hand-off still works.
  now = NOW_MS + 1;
  sdk.fire('onDialNumber', dialEvent({ startTimestamp: NOW_MS + 1 }));
  now += dial.LIFETIME_SECONDS * 1000 - 1;
  assert.ok(controller.handOff());
});

test('invalid numbers are rejected visibly and never produce a URI', () => {
  const { controller, sdk } = readyWidget();
  let ts = 10;
  for (const phoneNumber of ['*#100#', '+44 (0) 20 7946 0123', '123;ext=1', '12', '１２３４', '', null, undefined, 42]) {
    const result = sdk.fire('onDialNumber', dialEvent({ phoneNumber, startTimestamp: ts++ }));
    assert.equal(result.status, 'rejected', String(phoneNumber));
    assert.equal(result.uri, undefined);
  }
  assert.equal(controller.pending(), null);
  assert.ok(sdk.calls.some(([m]) => m === 'sendError'));
});

test('duplicate dial event is not dialed twice; a new click (new timestamp) is a new request', () => {
  const { controller, sdk } = readyWidget();
  const first = sdk.fire('onDialNumber', dialEvent());
  const again = sdk.fire('onDialNumber', dialEvent());
  assert.equal(first.status, 'pending');
  assert.equal(again.status, 'duplicate');
  assert.equal(controller.pending().uri, first.uri);
  // The user hands it to Sefirah once; a second click on the same request does nothing.
  assert.equal(controller.handOff(), first.uri);
  assert.equal(controller.handOff(), null);
  const next = sdk.fire('onDialNumber', dialEvent({ startTimestamp: NOW_MS + 10 }));
  assert.equal(next.status, 'pending');
  assert.notEqual(next.uri, first.uri);
});

test('duplicate without startTimestamp is suppressed only inside the click guard window', () => {
  let now = NOW_MS;
  const { sdk } = readyWidget({ now: () => now });
  const ev = dialEvent({ startTimestamp: undefined });
  assert.equal(sdk.fire('onDialNumber', ev).status, 'pending');
  now += 1000;
  assert.equal(sdk.fire('onDialNumber', ev).status, 'duplicate');
  now += dial.CLICK_GUARD_MS;
  assert.equal(sdk.fire('onDialNumber', ev).status, 'pending');
});

test('feature is off by default: logged out to HubSpot and dial events ignored', () => {
  const { controller, sdk, views } = makeWidget({ enabled: undefined });
  sdk.fire('onReady', { portalId: 1234567, hostUrl: HOST });
  assert.deepEqual(sdk.calls, [['initialized', { isLoggedIn: false }]]);
  assert.equal(sdk.fire('onDialNumber', dialEvent()).status, 'disabled');
  assert.equal(controller.pending(), null);
  assert.equal(views.at(-1).state, 'disabled');
});

test('stored toggle: only the exact value "1" enables, storage errors mean off', () => {
  const store = (v) => ({ getItem: (k) => (k === hc.ENABLED_STORAGE_KEY ? v : null) });
  assert.equal(hc.readEnabled(store('1')), true);
  for (const v of [null, '0', 'true', '', ' 1']) assert.equal(hc.readEnabled(store(v)), false, String(v));
  assert.equal(hc.readEnabled({ getItem: () => { throw new Error('blocked'); } }), false);
  assert.equal(hc.readEnabled(null), false);
});

test('enabled widget reports logged in only when embedded by an allowlisted HubSpot origin', () => {
  const ok = readyWidget();
  assert.deepEqual(ok.sdk.calls, [['initialized', { isLoggedIn: true }]]);

  for (const [embedderOrigin, hostUrl] of [
    ['https://evil.example', HOST],
    [HOST, 'https://evil.example'],
    [null, HOST],
    ['http://app.hubspot.com', 'http://app.hubspot.com'],
    ['https://app.hubspot.com.evil.example', 'https://app.hubspot.com.evil.example'],
  ]) {
    const w = makeWidget({ embedderOrigin });
    w.sdk.fire('onReady', { hostUrl });
    assert.deepEqual(w.sdk.calls, [], `${embedderOrigin} / ${hostUrl}`);
    assert.equal(w.sdk.fire('onDialNumber', dialEvent()).status, 'blocked');
    assert.equal(w.views.at(-1).state, 'blocked');
  }
});

test('dial events before onReady are ignored', () => {
  const { sdk } = makeWidget();
  assert.equal(sdk.fire('onDialNumber', dialEvent()).status, 'not-ready');
});

test('lifecycle: hand-off alone sends nothing to HubSpot and says the call state is unknown', () => {
  const { controller, sdk, views } = readyWidget();
  sdk.fire('onDialNumber', dialEvent());
  controller.handOff();
  assert.deepEqual(sdk.calls.map(([m]) => m), ['initialized']);
  const view = views.at(-1);
  assert.equal(view.state, 'handed-off');
  assert.match(view.message, /nezná|neví/);
});

test('lifecycle mapping only reports what Sefirah knows', () => {
  const ctx = { externalCallId: 'hs-req-0001', toNumber: '+420000000101', dialingContext: { portalId: 1 }, outgoingSent: false };
  // Link opened in the browser: nothing is known about the call.
  assert.deepEqual(hc.lifecycleMessages('handed-off', ctx).send, []);
  // DialResult Submitted = handed to the phone's transport -> outgoing call started, no engagement (F10 owns the record).
  const submitted = hc.lifecycleMessages('Submitted', ctx, NOW_MS);
  assert.deepEqual(submitted.send, [['outgoingCall', {
    externalCallId: 'hs-req-0001', toNumber: '+420000000101', callStartTime: NOW_MS, createEngagement: false, dialingContext: { portalId: 1 },
  }]]);
  // Never claim an answered call; Sefirah cannot tell.
  for (const state of ['Answered', 'Connected']) {
    const r = hc.lifecycleMessages(state, { ...ctx, outgoingSent: true });
    assert.deepEqual(r.send, []);
    assert.ok(r.unknown.length > 0);
  }
  // Rejected/expired/failed before Submitted: no call existed, nothing to end.
  for (const state of ['RejectedInput', 'Expired', 'Cancelled', 'Failed', 'AwaitingDevice']) {
    assert.deepEqual(hc.lifecycleMessages(state, ctx).send, [], state);
  }
  // Ended after a reported start: callCompleted only. callEnded needs an engagementId and an end status we do not have.
  const ended = hc.lifecycleMessages('Ended', { ...ctx, outgoingSent: true });
  assert.deepEqual(ended.send, [['callCompleted', { externalCallId: 'hs-req-0001', hideWidget: false }]]);
  assert.ok(ended.unknown.some((u) => /callEnded/.test(u)));
  // Ended without a reported start is not reported either.
  assert.deepEqual(hc.lifecycleMessages('Ended', ctx).send, []);
  // Unknown state never maps to a HubSpot message.
  assert.deepEqual(hc.lifecycleMessages('whatever', ctx).send, []);
});

test('vendored SDK is the pinned, unmodified 0.9.7 build and has the methods the widget calls', async () => {
  const fs = require('node:fs');
  const path = require('node:path');
  const crypto = require('node:crypto');
  const file = path.join(__dirname, '../hubspot-calling/vendor/calling-extensions-sdk@0.9.7/main.esm.js');
  const bytes = fs.readFileSync(file);
  assert.equal(crypto.createHash('sha256').update(bytes).digest('hex'), '2d37d7314a2b53f6aa849928490dabdd4db9705d41b555baf53c68ce7da2b83c');
  const sdk = await import('data:text/javascript;base64,' + bytes.toString('base64'));
  for (const method of ['initialized', 'outgoingCall', 'callCompleted', 'sendError']) {
    assert.equal(typeof sdk.default.prototype[method], 'function', method);
  }
});

test('SDK messages never carry engagement properties or answered/outcome data', () => {
  const all = ['handed-off', 'Submitted', 'Answered', 'Ended', 'Failed'].flatMap((s) =>
    hc.lifecycleMessages(s, { externalCallId: 'x1234567', toNumber: '+420000000101', dialingContext: {}, outgoingSent: s !== 'Submitted' }, NOW_MS).send);
  for (const [method, payload] of all) {
    assert.notEqual(method, 'callAnswered');
    assert.equal(payload.engagementProperties, undefined);
    assert.equal(payload.createEngagement === true, false);
  }
});
