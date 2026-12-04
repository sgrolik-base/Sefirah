// Lusha adapter (F14, off by default). Reads only data already visible on dashboard.lusha.com; never reveals ("Show
// phone"), clicks or calls Lusha APIs. ALL SELECTORS BELOW ARE ASSUMPTIONS, not verified against the live dashboard.
// The Lusha Chrome extension panel on LinkedIn is NOT covered: ASSUMED (not checked on the real panel) to live in
// Lusha's own chrome-extension:// frame, which another extension cannot read. Whatever its real structure, no
// linkedin.com permission is requested and it is treated as unavailable (see docs/integrations/lusha-apollo-context.md).
(function (root) {
  'use strict';
  const page = typeof module !== 'undefined' && module.exports ? require('../pagecontext.js') : root.SefirahPageContext;

  const SITE = {
    source: 'lusha',
    record: '[data-testid="contact-card"], [role="dialog"], [role="row"]',
    name: '[data-testid="contact-name"], h1',
    title: '[data-testid="contact-job-title"]',
    company: '[data-testid="contact-company-name"]',
    phone: 'a[href^="tel:" i], [data-testid="contact-phone"]',
    panelFrame: 'iframe[src*="lusha.com"], iframe[src^="chrome-extension:"]',
  };

  function contextFromUrl(href) {
    let url;
    try { url = new URL(href); } catch { return null; }
    if (url.protocol !== 'https:' || url.hostname !== 'dashboard.lusha.com') return null;
    return { source: 'lusha', crm: null, returnUrl: null };
  }

  const api = { source: 'lusha', label: 'Lusha', contextFromUrl, scan: (doc) => page.scanPage(doc, SITE) };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.SefirahAdapter = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
