// Options: the F14 Lusha/Apollo page-context switch. Off by default; turning it on asks Chrome for the two optional
// host permissions, turning it off removes them. The background registers/unregisters the content scripts.
(function () {
  'use strict';
  const FLAG = 'pageContextEnabled';
  const origins = globalThis.SefirahDialRequest.PAGE_CONTEXT_ORIGINS;
  const box = document.getElementById('pageContext');
  const status = document.getElementById('status');

  async function refresh() {
    const stored = await chrome.storage.local.get(FLAG);
    const granted = await chrome.permissions.contains({ origins });
    box.checked = stored[FLAG] === true && granted;
    status.textContent = box.checked ? 'Zapnuto.' : 'Vypnuto.';
  }

  box.addEventListener('change', async () => {
    if (box.checked) {
      // Must run inside the user's click: Chrome shows its own permission prompt.
      const granted = await chrome.permissions.request({ origins });
      await chrome.storage.local.set({ [FLAG]: granted });
    } else {
      await chrome.storage.local.set({ [FLAG]: false });
      await chrome.permissions.remove({ origins });
    }
    await refresh();
  });

  refresh();
})();
