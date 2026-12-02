# Task 3 — preserve drafts, activations and phone-line state

This feature branch adds an eight-entry activation queue, explicit SMS draft replacement/cancel, one-use confirmation tickets invalidated by draft/device/call changes, and visible non-modal rejection when a request cannot be safely opened. An invalid link disarms pending telephone requests. TEL is rejected during active calls or modal decisions; queue time is deducted from the original 60-second dial lifetime.

PhoneLineWatcher recovery is serialized with at most three recovery attempts per service lifetime. Old subscriptions are detached; cache writes, readiness and active-call publications are guarded by watcher identity across awaits. Recovery refreshes state; it never creates a dial request. After exhaustion restart the application. The separate PLT DeviceWatcher is not recovered by this change.

Validation: run the production-linked console projects tests/Sefirah.LogicChecks and tests/Sefirah.WatcherChecks. Build Windows x64 Release and net10.0-desktop without running the installer. Automated checks cannot establish visible UI behavior, real Bluetooth reconnect or audio. A failed draft dialog explicitly rejects the current and remaining queued requests with a non-modal notice; reopen links after closing any other modal.

Manual acceptance: cancel SMS replacement with text and attachment; change draft/device during confirmation; two cold/warm/tray activations; invalid link during pending dial; active call rejection; Bluetooth disconnect/reconnect and audio on an authorized test phone. No real call/SMS/CRM write or installation is part of automated validation. Installed3.2.0.7 remains Task2 until deployment.

Fork maintenance: this is an isolated feature on sgrolik-base/Sefirah. Keep commit order and apply docs/FORK-UPDATES.md when rebasing onto new upstream releases; export source patches after an accepted merge. Do not copy Store updates over custom code.

## Verified candidate
81/81 logic checks,7 watcher checks and5 overview interaction checks pass. Windows x64 Release and desktop Release build exit0. Terra implementation plus independent and whole-branch review; four medium findings fixed by root (cache/readiness race, modal failure, titlebar placement, stale call-event publication). Native UI/phone acceptance and actual deployment remain pending. See OVERVIEW.html for concise feature benefits and status.
