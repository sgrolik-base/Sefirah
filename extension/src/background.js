// MV3 service worker: turns a click message from an allowlisted CRM tab into a sefirah:dial URI
// and hands it to Windows by navigating that same tab to the custom scheme (Chrome then asks
// the user to open Sefirah). No network requests, no storage, no tokens.
importScripts('dialrequest.js');

chrome.runtime.onMessage.addListener((message, sender) => {
  if (!sender.tab || sender.id !== chrome.runtime.id) return;
  const uri = globalThis.SefirahDialRequest.uriFromMessage(
    message, sender.url, Math.floor(Date.now() / 1000), crypto.randomUUID());
  if (uri) chrome.tabs.update(sender.tab.id, { url: uri });
});
