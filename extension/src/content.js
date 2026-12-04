// Adds a "Volat přes Sefirah" button next to tel: links on allowlisted CRM pages.
// Reads only the tel: href and the page URL; no names, notes or other record data are collected.
// On Lusha/Apollo pages (F14, only when enabled in Options) it instead uses the adapter's read-only page scan: numbers
// already revealed on the page plus the name/title/company of the same record, shown as unverified. It never clicks.
(function () {
  'use strict';
  const dial = globalThis.SefirahDialRequest;
  const adapter = globalThis.SefirahAdapter;
  if (!dial || !adapter) return;
  const page = globalThis.SefirahPageContext;
  const pageMode = !!page && typeof adapter.scan === 'function';
  const MARK = 'data-sefirah-dial';
  const STATUS_ID = 'sefirah-page-context-status';

  function addButton(anchor, number, title, buildMessage) {
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = 'Volat přes Sefirah';
    button.title = title;
    button.style.cssText = 'margin-left:6px;font-size:12px;padding:1px 6px;cursor:pointer;';
    // Only real user clicks, and one per few seconds: a double-click or a scripted click() sends nothing.
    const send = dial.createClickHandler(() => {
      const message = buildMessage();
      if (!message) return;
      button.disabled = true;
      setTimeout(() => { button.disabled = false; }, dial.CLICK_GUARD_MS);
      chrome.runtime.sendMessage(message);
    });
    button.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      send(event);
    });
    anchor.insertAdjacentElement('afterend', button);
    return button;
  }

  function decorate(link) {
    if (link.hasAttribute(MARK)) return;
    link.setAttribute(MARK, '1');
    const number = dial.numberFromTelHref(link.getAttribute('href'));
    if (!number) return;
    addButton(link, number, 'Volat ' + number + ' přes Sefirah', () => {
      const context = adapter.contextFromUrl(location.href) || { source: adapter.source, crm: null, returnUrl: null };
      return { type: 'sefirah-dial', number, source: context.source, crm: context.crm, returnUrl: context.returnUrl };
    });
  }

  // Page mode: element -> its button. SPA lists reuse DOM nodes, so a rescan refreshes the tooltip in place.
  const buttons = new WeakMap();

  function decorateEntry(entry) {
    const element = entry.element;
    const title = page.buttonTitleFor(entry);
    const existing = buttons.get(element);
    if (existing) {
      if (existing.title !== title) existing.title = title;
      return;
    }
    if (element.hasAttribute(MARK)) return;
    element.setAttribute(MARK, '1');
    const button = addButton(element, entry.number, title, () => {
      // Re-read at click time: if the number is no longer shown as revealed, or the element now shows another number
      // or person than the tooltip did, nothing is sent and the tooltip is refreshed instead.
      const fresh = adapter.scan(document).entries.find((e) => e.element === element);
      const message = page.dialMessageIfShown(fresh, button.title);
      if (!message && fresh) button.title = page.buttonTitleFor(fresh);
      return message;
    });
    buttons.set(element, button);
  }

  function showStatus(result) {
    let chip = document.getElementById(STATUS_ID);
    if (!chip) {
      chip = document.createElement('div');
      chip.id = STATUS_ID;
      chip.style.cssText = 'position:fixed;right:12px;bottom:12px;z-index:2147483647;font:12px sans-serif;'
        + 'padding:4px 8px;border-radius:4px;background:#fff;color:#222;border:1px solid #999;pointer-events:none;';
      document.documentElement.appendChild(chip);
    }
    const text = page.statusText(result, adapter.label);
    if (chip.textContent !== text) chip.textContent = text;
  }

  function scan(root) {
    if (pageMode) {
      const result = adapter.scan(document);
      result.entries.forEach(decorateEntry);
      showStatus(result);
      return;
    }
    root.querySelectorAll('a[href^="tel:" i]').forEach(decorate);
  }

  // SPA pages mutate constantly; page mode batches the read-only rescans.
  let pending = null;
  function schedule() {
    if (!pageMode) { scan(document); return; }
    if (pending !== null) return;
    pending = setTimeout(() => { pending = null; scan(document); }, 300);
  }

  scan(document);
  new MutationObserver(schedule).observe(document.documentElement, { childList: true, subtree: true });
})();
