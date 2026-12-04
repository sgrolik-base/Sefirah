// F13: pure logic of the HubSpot calling widget. The SDK object is injected, so node tests use a fake.
// A HubSpot dial event becomes the same sefirah:dial DialRequest v1 the browser extension builds
// (dialrequest.js); there is no second dial path. Nothing is dialed until the user clicks the link.
(function (root) {
  'use strict';

  const dial = typeof module !== 'undefined' && module.exports ? require('../src/dialrequest.js') : root.SefirahDialRequest;

  const ENABLED_STORAGE_KEY = 'sefirah.hubspotCalling.enabled';
  // Must stay in sync with the HubSpot return hosts in dialrequest.js and DialRequestParser.cs.
  const ALLOWED_HOST_ORIGINS = ['https://app.hubspot.com', 'https://app-eu1.hubspot.com'];
  const OBJECT_TYPE_IDS = { CONTACT: '0-1', COMPANY: '0-2' };

  /** Off unless the widget's own toggle stored exactly "1". Blocked or missing storage means off. */
  function readEnabled(storage) {
    try { return !!storage && storage.getItem(ENABLED_STORAGE_KEY) === '1'; } catch { return false; }
  }

  /** Exact https origin match against the allowlist; a full URL is reduced to its origin first. */
  function allowedOrigin(value) {
    if (typeof value !== 'string') return null;
    let url;
    try { url = new URL(value); } catch { return null; }
    return ALLOWED_HOST_ORIGINS.includes(url.origin) ? url.origin : null;
  }

  /**
   * CRM identity of the dialed record. Type and ID always come from the same source: (objectType, objectId) or
   * (calleeInfo.calleeObjectTypeId, calleeInfo.calleeId). If any field present in the payload disagrees with the
   * chosen pair, the identity is dropped (number only) rather than pairing one record's type with another's ID.
   */
  function crmFromDialEvent(event) {
    const id = (v) => (typeof v === 'number' && Number.isSafeInteger(v) && v >= 0 ? String(v) : typeof v === 'string' ? v : null);
    const present = (v) => v !== undefined && v !== null;
    const callee = event.calleeInfo && typeof event.calleeInfo === 'object' ? event.calleeInfo : {};
    const portalId = id(event.portalId);
    const sources = [
      { rawType: event.objectType, type: OBJECT_TYPE_IDS[event.objectType], rawId: event.objectId },
      { rawType: callee.calleeObjectTypeId, type: ['0-1', '0-2'].includes(callee.calleeObjectTypeId) ? callee.calleeObjectTypeId : undefined, rawId: callee.calleeId },
    ];
    const chosen = sources.find((s) => s.type && id(s.rawId));
    if (!portalId || !chosen) return null;
    const objectType = chosen.type;
    const objectId = id(chosen.rawId);
    for (const s of sources) {
      if (present(s.rawType) && s.type !== objectType) return null;
      if (present(s.rawId) && id(s.rawId) !== objectId) return null;
    }
    return { portalId, objectType, objectId };
  }

  /**
   * HubSpot onDialNumber payload -> DialRequest v1 URI. Identity that would not pass Sefirah's rules is dropped
   * (number only); an invalid number rejects the whole request.
   */
  function dialRequestFromDialEvent(event, hostOrigin, requestId, nowSeconds) {
    if (!event || typeof event !== 'object') return null;
    const number = dial.normalizeNumber(event.phoneNumber);
    if (number === null) return null;
    const crm = crmFromDialEvent(event);
    const base = { number, source: 'hubspot', requestId, nowSeconds };
    const withCrm = crm && dial.buildDialRequestUri({
      ...base, crm, returnUrl: `${hostOrigin}/contacts/${crm.portalId}/record/${crm.objectType}/${crm.objectId}`,
    });
    const uri = withCrm || dial.buildDialRequestUri(base);
    return uri ? { uri, number } : null;
  }

  /**
   * Maps what Sefirah knows about a request to Calling SDK messages. The widget today only ever knows
   * "handed-off" (the user opened the link); the DialResult/CallEvent states need a Sefirah -> widget
   * channel that does not exist yet. Nothing is sent for anything Sefirah cannot tell.
   */
  function lifecycleMessages(state, ctx, nowMs) {
    const { externalCallId, toNumber, dialingContext, outgoingSent } = ctx;
    switch (state) {
      case 'Submitted':
        // Handed to the phone's transport. createEngagement:false: the HubSpot call record is owned by F10.
        return { send: [['outgoingCall', { externalCallId, toNumber, callStartTime: nowMs, createEngagement: false, dialingContext }]], unknown: [] };
      case 'Ended':
        if (!outgoingSent) return { send: [], unknown: ['konec hovoru bez ohlášeného startu se nehlásí'] };
        return {
          send: [['callCompleted', { externalCallId, hideWidget: false }]],
          unknown: ['callEnded vynechán: bez engagementId a bez spolehlivého callEndStatus'],
        };
      case 'Answered':
      case 'Connected':
        return { send: [], unknown: ['Sefirah neumí spolehlivě poznat zvednutí hovoru; callAnswered se neposílá'] };
      case 'handed-off':
        return { send: [], unknown: ['odkaz otevřen v prohlížeči; zda Sefirah požadavek přijala a hovor začal, widget neví'] };
      default:
        // RejectedInput, AwaitingDevice, Failed, Cancelled, Expired or anything unknown: no call existed to report.
        return { send: [], unknown: [] };
    }
  }

  /**
   * Wires a CallingExtensions instance (`Sdk` constructor) to the dial logic.
   * render(view) receives {state, message, uri?, number?}; handOff() is called from the user's click on the link.
   */
  function createWidgetController({ Sdk, enabled, embedderOrigin, now, randomId, render }) {
    let state = 'not-ready';
    let pending = null;
    let hostOrigin = null;
    const seen = new Map(); // dedupe key -> expiry (ms)

    const show = (message, extra = {}, viewState = state) => render({ state: viewState, message, ...extra });

    function dedupeKey(event) {
      const parts = [event.portalId, event.objectId, event.phoneNumber];
      return event.startTimestamp != null ? { key: parts.concat(event.startTimestamp).join('|'), ttl: dial.LIFETIME_SECONDS * 1000 }
        : { key: parts.join('|'), ttl: dial.CLICK_GUARD_MS };
    }

    const handlers = {
      onReady(data) {
        if (!enabled) {
          state = 'disabled';
          sdk.initialized({ isLoggedIn: false });
          show('Volání přes Sefirah je ve widgetu vypnuté.');
          return;
        }
        const host = allowedOrigin(data && data.hostUrl);
        if (!host || allowedOrigin(embedderOrigin) !== host) {
          state = 'blocked';
          show('Widget není vložen v povoleném HubSpot portálu; nic se nevytáčí.');
          return;
        }
        state = 'ready';
        hostOrigin = host;
        sdk.initialized({ isLoggedIn: true });
        show('Připraveno. Klikněte v HubSpotu na Volat.');
      },

      onDialNumber(event) {
        if (state !== 'ready') return { status: state };
        const t = now();
        for (const [k, exp] of seen) if (exp <= t) seen.delete(k);
        const { key, ttl } = dedupeKey(event || {});
        if (seen.has(key)) return { status: 'duplicate' };
        seen.set(key, t + ttl);
        const requestId = randomId();
        const built = dialRequestFromDialEvent(event, hostOrigin, requestId, Math.floor(t / 1000));
        if (!built) {
          pending = null;
          sdk.sendError({ message: 'Číslo nelze předat Sefirah (neplatný formát).' });
          show('Číslo odmítnuto: neplatný formát. Nic se nevytáčí.');
          return { status: 'rejected' };
        }
        pending = { ...built, externalCallId: requestId, dialingContext: event, handedOff: false, expiresAtMs: t + dial.LIFETIME_SECONDS * 1000 };
        show('Klikněte na „Volat přes Sefirah“ – teprve tím se požadavek předá Sefirah.', { uri: built.uri, number: built.number });
        return { status: 'pending', uri: built.uri };
      },
    };

    const sdk = new Sdk({ debugMode: false, eventHandlers: handlers });

    function handOff() {
      if (state !== 'ready' || !pending || pending.handedOff) return null;
      if (now() >= pending.expiresAtMs) {
        // Sefirah would reject the URI as expired; say so instead of claiming a hand-off.
        pending = null;
        show('Požadavek vypršel, klikněte znovu na Volat v HubSpotu.', {}, 'expired');
        return null;
      }
      pending.handedOff = true;
      for (const [method, payload] of lifecycleMessages('handed-off', pending).send) sdk[method](payload);
      show('Předáno Sefirah. Stav hovoru (spojeno, ukončeno) widget nezná; výsledek zapište v Sefirah.', { number: pending.number }, 'handed-off');
      return pending.uri;
    }

    return { handOff, pending: () => pending, state: () => state };
  }

  const api = { ENABLED_STORAGE_KEY, ALLOWED_HOST_ORIGINS, readEnabled, allowedOrigin, dialRequestFromDialEvent, lifecycleMessages, createWidgetController };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.SefirahHubSpotCalling = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
