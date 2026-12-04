# Refreshes mods/patches: a backup copy of every mod commit since mods/BASE (code changes only).
# The update script replays commits from master; these patches are for reading and for
# re-applying by hand (git am --keep-cr) if the git history is ever lost.
# Usage: .\mods\export-mods.ps1 [-Ref <branch>]   (default HEAD; history must be linear, see MODS.md)
param([string]$Ref = 'HEAD')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Set-Location $repo

$base = (Get-Content "$PSScriptRoot\BASE" -Raw).Trim()
# format-patch skips merge commits and lists the rest in one line, so a merge where both sides
# changed src since their fork point (merge resolution, mixed order) would not replay. Stop then.
foreach ($merge in git rev-list --merges "$base..$Ref") {
    $parents = (git rev-list --parents -n 1 $merge).Split(' ')
    $fork = git merge-base $parents[1] $parents[2]
    git diff --quiet $fork $parents[1] -- src; $left = $LASTEXITCODE
    git diff --quiet $fork $parents[2] -- src; $right = $LASTEXITCODE
    if ($left -ne 0 -and $right -ne 0) {
        throw "Merge $($merge.Substring(0, 7)) joins branches that both changed src; linearize first (MODS.md, 'Export z vetve s merge commity')."
    }
}
Remove-Item "$PSScriptRoot\patches\*.patch" -ErrorAction SilentlyContinue
git format-patch "$base..$Ref" -o mods/patches --no-signature -- src |
    ForEach-Object { Write-Host (Split-Path $_ -Leaf) }
Write-Host 'Done. Update mods/MODS.md if a mod was added or changed.'
