// Pure DialRequest v1 builder shared by the content scripts, the background worker and node tests.
// It never dials anything: it only produces a sefirah:dial URI that Sefirah validates again.
(function (root) {
  'use strict';

  const LIFETIME_SECONDS = 120; // Sefirah accepts at most 300 s.
  const CLICK_GUARD_MS = 5000; // repeat clicks inside this window are ignored
  const MAX_URI_LENGTH = 2048;
  const SOURCES = ['hubspot', 'compass', 'tel', 'other', 'apollo', 'lusha'];
  const RETURN_HOSTS = {
    hubspot: ['app.hubspot.com', 'app-eu1.hubspot.com'],
    compass: ['compass.basetools.cz'],
  };
  // F14: off by default. Pages whose already-revealed data may be read once the user turns the option on
  // (optional host permission). They never get a return URL or CRM identity, so they are not in RETURN_HOSTS.
  const PAGE_CONTEXT_SITES = {
    apollo: { hosts: ['app.apollo.io'], adapter: 'src/adapters/apollo.js' },
    lusha: { hosts: ['dashboard.lusha.com'], adapter: 'src/adapters/lusha.js' },
  };
  const PAGE_CONTEXT_ORIGINS = Object.values(PAGE_CONTEXT_SITES).flatMap((site) => site.hosts.map((h) => `https://${h}/*`));

  /** Content scripts the background registers only while the option is on and the host permission is granted. */
  function pageContextContentScripts() {
    return Object.entries(PAGE_CONTEXT_SITES).map(([source, site]) => ({
      id: 'sefirah-page-context-' + source,
      matches: site.hosts.map((h) => `https://${h}/*`),
      js: ['src/dialrequest.js', 'src/pagecontext.js', site.adapter, 'src/content.js'],
      runAt: 'document_idle',
    }));
  }
  const HUBSPOT_TYPES = ['contact', 'company', 'deal', '0-1', '0-2', '0-3'];

  /** Same rules as Sefirah's tel: parser: ASCII digits, optional leading +, visual separators only. */
  function normalizeNumber(raw) {
    if (typeof raw !== 'string') return null;
    if (raw.includes('(0)')) return null;
    let out = '';
    let digits = 0;
    for (const ch of raw) {
      if (ch >= '0' && ch <= '9') { out += ch; digits++; }
      else if (ch === '+' && out.length === 0) out += ch;
      else if (![' ', '-', '(', ')', '.', ' '].includes(ch)) return null;
    }
    return digits >= 3 && digits <= 20 ? out : null;
  }

  /** Same rule as Sefirah: https, allowlisted host, no query/fragment, and exactly the record page of `crm`. */
  function isAllowedReturnUrl(url, source, crm) {
    let parsed;
    try { parsed = new URL(url); } catch { return false; }
    const hosts = RETURN_HOSTS[source] || [];
    if (!crm || parsed.protocol !== 'https:' || parsed.port !== '' || parsed.username !== '' || parsed.password !== ''
      || !hosts.includes(parsed.hostname) || url.includes('\\') || url.includes('?') || url.includes('#')) return false;
    const path = parsed.pathname.endsWith('/') ? parsed.pathname.slice(0, -1) : parsed.pathname;
    if (source === 'hubspot') {
      return path === (/^0-/.test(crm.objectType)
        ? `/contacts/${crm.portalId}/record/${crm.objectType}/${crm.objectId}`
        : `/contacts/${crm.portalId}/${crm.objectType}/${crm.objectId}`);
    }
    return source === 'compass' && path === `/clients/${crm.objectId}`;
  }

  function validIdentity(source, crm) {
    if (crm == null) return true;
    const digits = (v, max) => typeof v === 'string' && v.length > 0 && v.length <= max && /^[0-9]+$/.test(v);
    if (!digits(crm.objectId, 20)) return false;
    if (source === 'hubspot') return digits(crm.portalId, 12) && HUBSPOT_TYPES.includes(crm.objectType);
    if (source === 'compass') return crm.portalId == null && crm.objectType === 'client';
    return false;
  }

  /**
   * Builds sefirah:dial?v=1&... or returns null when any field would be rejected by Sefirah.
   * @param {{number:string, source:string, crm?:{portalId?:string, objectType:string, objectId:string}|null,
   *          name?:string|null, returnUrl?:string|null, requestId:string, nowSeconds:number}} input
   */
  function buildDialRequestUri(input) {
    const { source, crm = null, name = null, returnUrl = null, requestId, nowSeconds } = input || {};
    if (!SOURCES.includes(source)) return null;
    if (typeof requestId !== 'string' || !/^[A-Za-z0-9_-]{8,64}$/.test(requestId)) return null;
    if (!Number.isSafeInteger(nowSeconds) || nowSeconds <= 0) return null;
    const number = normalizeNumber(input.number);
    if (number === null || !validIdentity(source, crm)) return null;
    if (returnUrl != null && !isAllowedReturnUrl(returnUrl, source, crm)) return null;
    const params = [
      ['v', '1'], ['id', requestId], ['n', number], ['src', source],
      ['ts', String(nowSeconds)], ['exp', String(nowSeconds + LIFETIME_SECONDS)],
    ];
    if (crm) {
      if (crm.portalId != null) params.push(['portal', crm.portalId]);
      params.push(['type', crm.objectType], ['oid', crm.objectId]);
    }
    if (name != null) {
      const trimmed = String(name).trim();
      if (trimmed.length === 0 || trimmed.length > 80 || /[\u0000-\u001f\u007f-\u009f‎‏‪-‮⁦-⁩]/.test(trimmed)) return null;
      params.push(['name', trimmed]);
    }
    if (returnUrl != null) params.push(['ret', returnUrl]);
    const uri = 'sefirah:dial?' + params.map(([k, v]) => k + '=' + encodeURIComponent(v)).join('&');
    return uri.length <= MAX_URI_LENGTH ? uri : null;
  }

  /** Reads the number from a tel: href. Returns null for USSD, lists, extensions or broken escapes. */
  function numberFromTelHref(href) {
    if (typeof href !== 'string' || !/^tel:/i.test(href)) return null;
    const rest = href.slice(4);
    if (/[?#;,]/.test(rest)) return null;
    let decoded;
    try { decoded = decodeURIComponent(rest); } catch { return null; }
    return normalizeNumber(decoded);
  }

  /**
   * Background-side handling of a content-script message. The sender URL must be an allowlisted CRM page;
   * the message itself is untrusted page-derived data. Lusha/Apollo pages count only with `pageContextEnabled: true`.
   */
  function uriFromMessage(message, senderUrl, nowSeconds, requestId, options = {}) {
    if (!message || message.type !== 'sefirah-dial') return null;
    let origin;
    try { origin = new URL(senderUrl); } catch { return null; }
    let source = Object.keys(RETURN_HOSTS).find((s) => RETURN_HOSTS[s].includes(origin.hostname));
    if (!source && options.pageContextEnabled === true) {
      source = Object.keys(PAGE_CONTEXT_SITES).find((s) => PAGE_CONTEXT_SITES[s].hosts.includes(origin.hostname));
    }
    if (!source || origin.protocol !== 'https:' || message.source !== source) return null;
    return buildDialRequestUri({
      number: message.number, source, crm: message.crm || null, name: message.name || null,
      returnUrl: message.returnUrl || null, requestId, nowSeconds,
    });
  }

  /**
   * Click handler guard for the injected button: only real user clicks (event.isTrusted), and at most one
   * accepted click per `windowMs`, so a double-click cannot produce two DialRequests.
   */
  function createClickHandler(onAccept, now = () => Date.now(), windowMs = CLICK_GUARD_MS) {
    let last = -Infinity;
    return function (event) {
      if (!event || event.isTrusted !== true) return false;
      const t = now();
      if (t - last < windowMs) return false;
      last = t;
      onAccept(event);
      return true;
    };
  }

  const api = {
    buildDialRequestUri, numberFromTelHref, normalizeNumber, isAllowedReturnUrl, uriFromMessage, createClickHandler,
    pageContextContentScripts, PAGE_CONTEXT_ORIGINS, LIFETIME_SECONDS, CLICK_GUARD_MS,
  };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.SefirahDialRequest = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
