# Safe external dialing

External `tel:` links accept one ordinary telephone target: 3–20 ASCII digits, an optional single leading `+`, and spaces, hyphens, parentheses or dots as visual separators. They reject service codes, multiple recipients, extensions, phone-context, fragments, queries, malformed escapes and unsupported characters. `(0)` notation is rejected because removing or retaining it can change the target. Percent escapes are decoded once. Manual dialing retains the existing `*` and `#` support.

SMS links can contain multiple recipients or a body-only draft. Each supplied recipient must satisfy the ordinary number subset; authority-shaped or slash-containing targets, including percent-encoded slashes, are rejected rather than truncated. Malformed escapes in body text remain literal for compatibility. `body=` is percent-decoded as before, including Unicode and literal `+`; other query parameters remain ignored. No SMS is automatically sent. Only the actual `sefirah://<package>` scheme is routed to screen mirroring.

The existing auto-dial setting and default are unchanged. When enabled, a validated external number is submitted once when its phone line is ready, with a 60-second deadline. The user can cancel while waiting; editing the number, changing the bound phone or changing an already-known transport cancels the pending request. An overlapping request is rejected. The request is in memory only. `Submitted` means the phone API accepted the submission; it does not prove the call connected. An audio routing failure after submission remains submitted with a warning and does not trigger a retry. The Windows audio API returns a status as well as potentially throwing: [ChangeAudioDeviceAsync](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.calls.phonecall.changeaudiodeviceasync) and [PhoneCallOperationStatus](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.calls.phonecalloperationstatus).

`tests/Sefirah.LogicChecks` compiles the actual parser, coordinator and outcome mapping against a fake clock and fake transport. It does not exercise Windows activation, Bluetooth, real calls, audio hardware or the rendered UI. Verify those separately on an authorized test setup. Building does not install the application or change Windows associations.

## Build and verification

From `src/`, with .NET 10 and the existing restored dependencies, build both targets without installing or launching the app:

```powershell
dotnet build Sefirah\Sefirah.csproj -f net10.0-desktop -p:Platform=x64 -c Release --no-restore
dotnet build Sefirah\Sefirah.csproj -f net10.0-windows10.0.26100 -p:Platform=x64 -c Release --no-restore "-p:SefirahMrmSupportDll=<path-to-x64-mrmsupport.dll>"
```

The Windows DLL path depends on the installed Microsoft Windows SDK BuildTools package. The `--no-restore` option requires valid local assets and cached packages. Run the targets sequentially because they share build intermediates. Run the logic suite using `tests/README.md`; the suite's fakes do not demonstrate live device behavior. `mods/build-install.ps1` performs installation and must not be substituted for the build-only commands.

Before claiming an installed release works, use an authorized test phone and installation to verify cold and warm activation, offline wait/cancel and late reconnect, device switching, status visibility, and physical audio. Never use customer numbers for these checks. Independent source and test reviews are separate from a successful build.

## Fix round 1 boundaries

Before the main page exists, each telephone or SMS activation replaces the one pending activation. Rejection clears older pending work. A request ID is created at this internal activation boundary and retained through its handoff to the coordinator. Replaying the same internal ID cannot submit twice, while a separately received activation gets a new ID and may intentionally redial. Windows does not provide a proven stable origin ID here; no Windows replay deduplication is claimed.

While waiting for an initially unknown phone, the first observed phone is pinned; switching or disconnecting after that cancels the wait. Once submitted, a later device switch cannot cancel the handoff: its completion is labeled as a result for the previous phone. History dialing opens the dialer result pane even when an overlap is rejected; an accepted history action shows its selected target. Narrow-layout behavior has source-level wiring checks and build evidence only, not live GUI verification.

A rejected TEL or SMS activation disarms an older request still awaiting a phone; if submission has already begun, the result remains attributed to that earlier handoff. Active-phone changes are observed at the device event boundary, and a later change also labels an already completed result as belonging to the previous phone. Dispatcher and live Windows event behavior still require separate integration validation.

Manual and history calls own the visible result once accepted. Queued or later external-coordinator notifications cannot overwrite that newer result. A new accepted external action restores external status ownership; rejection during an in-flight manual action does not revive an older external result. This view-model guard is source-reviewed and compiled, not exercised by the standalone logic runner.

The logic runner contains 71 behavioral checks over real production helpers and fake clocks/transports. The former exact-source-text history assertion was removed; history layout and view-model dispatch wiring have source-review evidence only.
