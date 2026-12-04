// Browser glue for the HubSpot calling widget: DOM + the vendored Calling Extensions SDK.
// All decisions live in hubspot-calling.js (tested with node --test); this file only renders and forwards clicks.
import CallingExtensions from './vendor/calling-extensions-sdk@0.9.7/main.esm.js';

const hc = globalThis.SefirahHubSpotCalling;
const $ = (id) => document.getElementById(id);

function safeStorage() {
  try { return window.localStorage; } catch { return null; }
}

/** Origin of the frame that embeds this widget; null when it cannot be determined (the widget then stays blocked). */
function embedderOrigin() {
  if (window.parent === window) return null;
  const ancestors = window.location.ancestorOrigins;
  // Every ancestor must be the same origin: a HubSpot page framed by another site does not count.
  if (ancestors && ancestors.length > 0) return Array.from(ancestors).every((o) => o === ancestors[0]) ? ancestors[0] : null;
  try { return document.referrer ? new URL(document.referrer).origin : null; } catch { return null; }
}

const storage = safeStorage();
const enabledBox = $('enabled');
enabledBox.checked = hc.readEnabled(storage);
enabledBox.addEventListener('change', () => {
  try {
    if (enabledBox.checked) storage.setItem(hc.ENABLED_STORAGE_KEY, '1');
    else storage.removeItem(hc.ENABLED_STORAGE_KEY);
  } catch {
    enabledBox.checked = false;
  }
  window.location.reload();
});

const dialLink = $('dial');
function render(view) {
  $('status').textContent = view.message;
  const number = $('number');
  number.hidden = !view.number;
  number.textContent = view.number || '';
  if (view.uri) {
    dialLink.href = view.uri;
    dialLink.hidden = false;
  } else {
    dialLink.removeAttribute('href');
    dialLink.hidden = true;
  }
}

const controller = hc.createWidgetController({
  Sdk: CallingExtensions,
  enabled: hc.readEnabled(storage),
  embedderOrigin: embedderOrigin(),
  now: () => Date.now(),
  randomId: () => crypto.randomUUID(),
  render,
});

// Only a real click hands the request over, and only once; the browser then asks to open Sefirah.
// handOff() re-renders (removing the href), so the navigation is started explicitly inside the click.
dialLink.addEventListener('click', (event) => {
  event.preventDefault();
  if (!event.isTrusted) return;
  const uri = controller.handOff();
  if (uri) window.location.href = uri;
});

if (controller.state() === 'not-ready') {
  render({ message: window.parent === window ? 'Otevřeno mimo HubSpot: widget funguje jen uvnitř HubSpot calling okna.' : 'Čeká na HubSpot…' });
}
