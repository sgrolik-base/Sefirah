// MV3 service worker: turns a click message from an allowlisted CRM tab into a sefirah:dial URI
// and hands it to Windows by navigating that same tab to the custom scheme (Chrome then asks
// the user to open Sefirah). No network requests, no tokens; storage holds only the F14 on/off option.
importScripts('dialrequest.js');

const PAGE_CONTEXT_FLAG = 'pageContextEnabled';

/** F14 (Lusha/Apollo page context) counts as on only with the option set AND the optional host permission granted. */
async function pageContextEnabled() {
  try {
    const stored = await chrome.storage.local.get(PAGE_CONTEXT_FLAG);
    return stored[PAGE_CONTEXT_FLAG] === true
      && await chrome.permissions.contains({ origins: globalThis.SefirahDialRequest.PAGE_CONTEXT_ORIGINS });
  } catch {
    return false;
  }
}

/** Registers the Lusha/Apollo content scripts while F14 is on, removes them otherwise. */
async function applyPageContextScripts() {
  const scripts = globalThis.SefirahDialRequest.pageContextContentScripts();
  const registered = await chrome.scripting.getRegisteredContentScripts({ ids: scripts.map((s) => s.id) });
  if (registered.length > 0) await chrome.scripting.unregisterContentScripts({ ids: registered.map((s) => s.id) });
  if (await pageContextEnabled()) await chrome.scripting.registerContentScripts(scripts);
}

// Serialised: two events at once (option + permission change) must not register the same script ids twice.
let syncing = Promise.resolve();
function syncPageContextScripts() {
  syncing = syncing.then(applyPageContextScripts).catch(() => {});
  return syncing;
}

chrome.runtime.onInstalled.addListener(syncPageContextScripts);
chrome.runtime.onStartup.addListener(syncPageContextScripts);
chrome.permissions.onAdded.addListener(syncPageContextScripts);
chrome.permissions.onRemoved.addListener(syncPageContextScripts);
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && PAGE_CONTEXT_FLAG in changes) syncPageContextScripts();
});

chrome.runtime.onMessage.addListener((message, sender) => {
  if (!sender.tab || sender.id !== chrome.runtime.id) return;
  pageContextEnabled().then((enabled) => {
    const uri = globalThis.SefirahDialRequest.uriFromMessage(
      message, sender.url, Math.floor(Date.now() / 1000), crypto.randomUUID(), { pageContextEnabled: enabled });
    if (uri) chrome.tabs.update(sender.tab.id, { url: uri });
  });
});
