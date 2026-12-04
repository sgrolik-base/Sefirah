// Compass adapter. The client page path (/clients/{id}) is an ASSUMPTION, not verified against the live Compass DOM/routes.
// Without a recognised client page the call still works with the number only.
// NOT loaded by manifest.json: on Compass calls go through tel: links (third-party linkifier + Sefirah tel: handler), and a
// second button next to the same number would duplicate them. Kept for sefirah:dial validation tests and a possible re-enable
// (docs/integrations/compass-direct.md).
(function (root) {
  'use strict';

  function contextFromUrl(href) {
    let url;
    try { url = new URL(href); } catch { return null; }
    if (url.protocol !== 'https:' || url.hostname !== 'compass.basetools.cz') return null;
    const match = /^\/clients\/([0-9]{1,20})\/?$/.exec(url.pathname);
    return {
      source: 'compass',
      crm: match ? { portalId: null, objectType: 'client', objectId: match[1] } : null,
      returnUrl: match ? url.origin + url.pathname : null,
    };
  }

  const api = { source: 'compass', contextFromUrl };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.SefirahAdapter = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
