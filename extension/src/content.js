// Adds a "Volat přes Sefirah" button next to tel: links on allowlisted CRM pages.
// Reads only the tel: href and the page URL; no names, notes or other record data are collected.
(function () {
  'use strict';
  const dial = globalThis.SefirahDialRequest;
  const adapter = globalThis.SefirahAdapter;
  if (!dial || !adapter) return;
  const MARK = 'data-sefirah-dial';

  function decorate(link) {
    if (link.hasAttribute(MARK)) return;
    link.setAttribute(MARK, '1');
    const number = dial.numberFromTelHref(link.getAttribute('href'));
    if (!number) return;
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = 'Volat přes Sefirah';
    button.title = 'Volat ' + number + ' přes Sefirah';
    button.style.cssText = 'margin-left:6px;font-size:12px;padding:1px 6px;cursor:pointer;';
    // Only real user clicks, and one per few seconds: a double-click or a scripted click() sends nothing.
    const send = dial.createClickHandler(() => {
      button.disabled = true;
      setTimeout(() => { button.disabled = false; }, dial.CLICK_GUARD_MS);
      const context = adapter.contextFromUrl(location.href) || { source: adapter.source, crm: null, returnUrl: null };
      chrome.runtime.sendMessage({
        type: 'sefirah-dial', number, source: context.source, crm: context.crm, returnUrl: context.returnUrl,
      });
    });
    button.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      send(event);
    });
    link.insertAdjacentElement('afterend', button);
  }

  function scan(root) {
    root.querySelectorAll('a[href^="tel:" i]').forEach(decorate);
  }

  scan(document);
  new MutationObserver(() => scan(document)).observe(document.documentElement, { childList: true, subtree: true });
})();
