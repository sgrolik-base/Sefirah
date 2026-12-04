// node --test "extension/tests/*.test.js"
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const manifest = require('../manifest.json');

// On Compass the user already calls through tel: links (a third-party "Telephone Number Detection" extension turns visible
// numbers into tel: links, Sefirah handles tel:). A second "Volat přes Sefirah" button next to the same number would be a
// duplicate, conflicting action, so this extension does not run on Compass at all. See docs/integrations/compass-direct.md.
test('extension adds nothing on Compass (no content script, no host permission)', () => {
  const matches = manifest.content_scripts.flatMap((c) => c.matches);
  assert.ok(matches.every((m) => !m.includes('compass.basetools.cz')));
  assert.ok(manifest.host_permissions.every((h) => !h.includes('compass.basetools.cz')));
});

test('HubSpot content script is unchanged', () => {
  const hubspot = manifest.content_scripts.find((c) => c.matches.includes('https://app.hubspot.com/*'));
  assert.deepEqual(hubspot.js, ['src/dialrequest.js', 'src/adapters/hubspot.js', 'src/content.js']);
});
