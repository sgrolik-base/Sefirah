# Sefirah fork — installation and upstream updates

This is sgrolik-base/Sefirah, based on shrimqy/Sefirah. The upstream base is pinned in mods/BASE; custom commits remain in this fork. Never overwrite this fork with a fresh upstream checkout or install a Store update over it expecting custom code to survive.

## Installed build

The release checkout is separate from ongoing development. The package keeps its existing Windows identity so LocalState, pairing certificate, contacts and preferences survive. A local fork-install.json receipt records the fork, source and binary hash. Installation is a per-user re-registration, not uninstall/reinstall. Rollback copies are private local files; never commit them or upload them to this public fork.

## When a new upstream version is released

1. Start in a clean checkout of this fork's master. Fetch this fork first and ensure local master matches it. Keep origin=sgrolik-base/Sefirah and upstream=shrimqy/Sefirah.
2. Run mods/Update-From-Upstream.cmd. The script fetches upstream, creates update/upstream-<sha>, and rebases custom commits from mods/BASE onto the chosen upstream target. It does not update master or install anything. An existing update branch or failed fetch stops the operation rather than overwriting work. Use -UpstreamRef for a reviewed release tag instead of the default upstream/master when appropriate.
3. Resolve conflicts one custom change at a time; git add only reviewed files and git rebase --continue. If uncertain, git rebase --abort. Preserve all custom functionality and tests. On a conflict-free run the script records the new mods/BASE automatically. After a conflict the script has exited: once the entire rebase completes, run the exact Set-Content mods/BASE and git add/commit commands printed by the script. Verify mods/BASE equals the chosen upstream target SHA before opening the PR; rebase --continue alone does not finalize it.
4. Run tests/Sefirah.LogicChecks, build the Windows target, and review the complete update diff. Verify cold/warm/tray activation, number validation, cancellation, phone switching, SMS drafts and real audio on a test phone. Review dependency advisories. A merge without conflicts is not proof of correct behavior.
5. Create a PR into this fork's master. After acceptance/merge, back up the installed app and its LocalState and verify the backup completed before building/installing the fork. The generic mods/build-install.ps1 helper does not create or verify that backup for you. Run mods/export-mods.ps1 to refresh source-only fallback patches through a separate PR. The patch backup excludes tests/docs; keep a git bundle for the full fork history too.

The seven source patches were replayed on the pinned original base and compared against the reviewed source. The updater was exercised in an isolated synthetic Git repository: upstream additions plus custom feature preserved, master unchanged, and an existing update branch refused. This verifies the workflow mechanics; unknown future releases may require conflict resolution or API adaptation.

## Rollback

Do not use Remove-AppxPackage for routine rollback: it can remove data. Restore the backed-up app files, set the backup manifest to a version newer than the currently registered package, and re-register that manifest. Restore LocalState only while Sefirah is stopped and only when needed. The installed certificate/private data backup stays local.
