// F14 page context (Lusha/Apollo): reads ONLY what the open page already shows. It never clicks, never reveals,
// never calls Lusha/Apollo or any network API. Everything it returns is unverified; a missing field stays null and an
// unreachable (cross-origin) panel is reported as "nedostupné" instead of being guessed.
(function (root) {
  'use strict';
  const dial = typeof module !== 'undefined' && module.exports ? require('./dialrequest.js') : root.SefirahDialRequest;

  // A partial number such as "+420 604" (rest hidden) must not pass as a number.
  const MIN_DIGITS = 8;
  // Reveal buttons, hidden and visibly masked/blurred elements: their digits are not "already revealed".
  const NOT_REVEALED = 'button, [role="button"], [aria-hidden="true"], [hidden], [class*="blur"], [class*="mask"], [class*="locked"], [style*="blur"]';
  const MASK_CHARS = /[*•●∙]|[xX×]{3,}/;
  const UNSAFE_NAME = /[\u0000-\u001f\u007f-\u009f‎‏‪-‮⁦-⁩]/;

  function cleanText(element, maxLength) {
    if (!element) return null;
    const text = String(element.textContent || '').replace(/\s+/g, ' ').trim();
    if (text.length === 0 || text.length > maxLength || MASK_CHARS.test(text)) return null;
    return text;
  }

  const TRANSPARENT = /^transparent$|^rgba\(.*,\s*0(\.0*)?\)$/;

  /** Next ancestor, crossing an open shadow root to its host. */
  function parentOf(el) {
    const parent = el.parentNode;
    return parent && parent.nodeType === 11 && parent.host ? parent.host : parent;
  }

  /**
   * Not visibly shown: hidden/zero-size/opacity 0 (checkVisibility, getClientRects), transparent text, or a CSS blur on
   * the element or ANY ancestor up to the root (filter is not inherited, so a blurred card can be far up the tree).
   * Real browser only; the test DOM has no computed style unless a test provides one.
   */
  function looksBlurred(element) {
    if (typeof element.checkVisibility === 'function'
      && !element.checkVisibility({ opacityProperty: true, visibilityProperty: true })) return true;
    if (typeof element.getClientRects === 'function' && element.getClientRects().length === 0) return true;
    const view = element.ownerDocument && element.ownerDocument.defaultView;
    if (!view || typeof view.getComputedStyle !== 'function') return false;
    const own = view.getComputedStyle(element);
    if (own && TRANSPARENT.test(String(own.color || '').trim())) return true;
    for (let el = element; el && el.nodeType === 1; el = parentOf(el)) {
      const style = view.getComputedStyle(el);
      if (style && ((style.filter || '').includes('blur') || style.visibility === 'hidden' || style.display === 'none')) return true;
    }
    return false;
  }

  function numberOf(element) {
    const href = element.getAttribute('href');
    const number = href != null && /^tel:/i.test(href)
      ? dial.numberFromTelHref(href)
      : dial.normalizeNumber(cleanText(element, 40) || '');
    if (!number || number.replace(/\D/g, '').length < MIN_DIGITS) return null;
    return number;
  }

  /** Name/title/company from the same record (card, dialog or row) as the number; nothing from elsewhere on the page. */
  function contextFrom(record, site) {
    const field = (selector, max) => (record ? cleanText(record.querySelector(selector), max) : null);
    return {
      source: site.source,
      verified: false,
      name: field(site.name, 120),
      title: field(site.title, 120),
      company: field(site.company, 120),
    };
  }

  function scanDocument(doc, site) {
    const entries = [];
    const seen = new Set();
    for (const element of doc.querySelectorAll(site.phone)) {
      if (element.closest(NOT_REVEALED) || looksBlurred(element)) continue;
      const number = numberOf(element);
      if (!number) continue;
      const record = element.closest(site.record);
      const context = contextFrom(record, site);
      const key = number + '|' + context.name + '|' + context.company;
      if (seen.has(key)) continue;
      seen.add(key);
      entries.push({ element, number, context });
    }
    return entries;
  }

  /**
   * @returns {{status:'ok'|'unavailable', reason:null|'iframe'|'not-found', entries:Array<{element, number:string,
   *   context:{source:string, verified:false, name:string|null, title:string|null, company:string|null}}>}}
   */
  function scanPage(doc, site) {
    let entries = scanDocument(doc, site);
    let unreachable = false;
    if (entries.length === 0) {
      for (const frame of doc.querySelectorAll(site.panelFrame)) {
        let inner = null;
        try { inner = frame.contentDocument; } catch { inner = null; }
        if (inner) entries = entries.concat(scanDocument(inner, site));
        else unreachable = true;
      }
    }
    if (entries.length > 0) return { status: 'ok', reason: null, entries };
    return { status: 'unavailable', reason: unreachable ? 'iframe' : 'not-found', entries: [] };
  }

  const LABELS = { apollo: 'Apollo', lusha: 'Lusha' };

  function labelFor(context) {
    return `${LABELS[context.source] || context.source} (ze stránky, neověřeno): ${context.name || 'jméno nedostupné'}`
      + ` · ${context.title || 'pozice nedostupná'} · ${context.company || 'firma nedostupná'}`;
  }

  function statusText(result, label) {
    if (result.status !== 'ok') return `Sefirah · ${label}: nedostupné`;
    const n = result.entries.length;
    const word = n === 1 ? 'číslo' : n < 5 ? 'čísla' : 'čísel';
    return `Sefirah · ${label}: ${n} ${word} ze stránky (neověřeno)`;
  }

  /** Only number, source and a safe name go to Sefirah: DialRequest v1 has no company/title field. */
  function dialMessageFor(entry) {
    const name = entry.context.name;
    const safeName = typeof name === 'string' && name.length <= 80 && !UNSAFE_NAME.test(name) ? name : null;
    return { type: 'sefirah-dial', number: entry.number, source: entry.context.source, crm: null, returnUrl: null, name: safeName };
  }

  /** Tooltip of the dial button: the number and the person it will call. */
  function buttonTitleFor(entry) {
    return 'Volat ' + entry.number + ' přes Sefirah\n' + labelFor(entry.context);
  }

  /**
   * Click-time gate: the fresh scan must still show what the tooltip showed. SPA lists reuse DOM nodes, so the same
   * element can now hold another person or number; then nothing is sent (the caller refreshes the tooltip).
   */
  function dialMessageIfShown(fresh, shownTitle) {
    if (!fresh || buttonTitleFor(fresh) !== shownTitle) return null;
    return dialMessageFor(fresh);
  }

  const api = { scanPage, labelFor, statusText, dialMessageFor, buttonTitleFor, dialMessageIfShown, MIN_DIGITS };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.SefirahPageContext = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
