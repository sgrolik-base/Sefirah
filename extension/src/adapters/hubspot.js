// HubSpot adapter: derives the CRM identity from the record page URL only (no DOM scraping of names).
// URL shapes are taken from public HubSpot record links and are NOT verified against the user's portal.
(function (root) {
  'use strict';

  const HOSTS = ['app.hubspot.com', 'app-eu1.hubspot.com'];
  const LEGACY_TYPES = { contact: 'contact', company: 'company', deal: 'deal' };

  /** /contacts/{portalId}/record/{0-1|0-2|0-3}/{objectId} or legacy /contacts/{portalId}/{contact|company|deal}/{objectId} */
  function contextFromUrl(href) {
    let url;
    try { url = new URL(href); } catch { return null; }
    if (url.protocol !== 'https:' || !HOSTS.includes(url.hostname)) return null;
    const parts = url.pathname.split('/').filter(Boolean);
    if (parts[0] !== 'contacts' || !/^[0-9]{1,12}$/.test(parts[1] || '')) return null;
    let objectType = null;
    let objectId = null;
    if (parts[2] === 'record' && /^0-[123]$/.test(parts[3] || '')) { objectType = parts[3]; objectId = parts[4]; }
    else if (LEGACY_TYPES[parts[2]]) { objectType = LEGACY_TYPES[parts[2]]; objectId = parts[3]; }
    if (!objectType || !/^[0-9]{1,20}$/.test(objectId || '')) return null;
    return {
      source: 'hubspot',
      crm: { portalId: parts[1], objectType, objectId },
      returnUrl: url.origin + url.pathname, // query and hash dropped
    };
  }

  const api = { source: 'hubspot', contextFromUrl };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.SefirahAdapter = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
