// Apollo adapter (F14, off by default). Reads only data already visible on app.apollo.io; never reveals, clicks or calls
// Apollo APIs. ALL SELECTORS BELOW ARE ASSUMPTIONS, not verified against the live app (obfuscated class names change);
// until verified the adapter may find nothing, and then the page shows "nedostupné" instead of guessing.
(function (root) {
  'use strict';
  const page = typeof module !== 'undefined' && module.exports ? require('../pagecontext.js') : root.SefirahPageContext;

  const SITE = {
    source: 'apollo',
    // One person: profile, side panel/dialog, or one row of a people list.
    record: '[data-testid="person-profile"], [role="dialog"], [role="row"]',
    name: '[data-testid="person-name"], h1',
    title: '[data-testid="person-title"]',
    company: '[data-testid="person-company"], a[href*="#/organizations/"]',
    phone: 'a[href^="tel:" i], [data-testid="phone-number"]',
    panelFrame: 'iframe[src*="apollo.io"], iframe[src^="chrome-extension:"]',
  };

  function contextFromUrl(href) {
    let url;
    try { url = new URL(href); } catch { return null; }
    if (url.protocol !== 'https:' || url.hostname !== 'app.apollo.io') return null;
    return { source: 'apollo', crm: null, returnUrl: null };
  }

  const api = { source: 'apollo', label: 'Apollo', contextFromUrl, scan: (doc) => page.scanPage(doc, SITE) };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.SefirahAdapter = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
