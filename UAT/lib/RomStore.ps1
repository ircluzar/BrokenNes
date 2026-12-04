# The local ROM store (default C:\BrokenNes-work\romstore, BROKENNES_ROMSTORE overrides): one lookup for every UAT script.
# The tests name ROMs by the path they had on the NAS (X:\EMULATION\<library>\..., T:\BrokenDev\..., T:\VRUN_Demo\...) or in a
# folder that is rebuilt from it (C:\BrokenNes-work\sega_roms, sega_roster). Resolve-RomStorePath gives the store's copy of that
# file when the store has it. When it does not: a path on this machine is returned as written; a path on the NAS is NOT read (see
# Protect-RomStoreNas below: one "ROM not in local store" line and a skip, unless BROKENNES_ALLOW_NAS=1).
# Same rules as Workshop\RomStore.cs. The store's own README.txt / REMAP.md describe its layout. ROMs are never in git.

$script:RomStoreLibraries = @(      # NAS library folder -> the store's console folder (longest prefixes first)
    @('X:/EMULATION/Nintendo Entertainment System',          'nes'),
    @('X:/EMULATION/Super Nintendo/Super Nintendo (U)',      'snes'),
    @('X:/EMULATION/Super Nintendo',                         'snes'),
    @('X:/EMULATION/GameBoy Color',                          'gbc'),
    @('X:/EMULATION/GameBoy',                                'gb'),
    @('X:/EMULATION/Sega Master System',                     'sms'),
    @('X:/EMULATION/Sega Game Gear',                         'gg'),
    @('X:/EMULATION/Sega Genesis',                           'md')
)
# a folder of one console's games set by hand wins over the store (BROKENNES_SMS_ROMS is not one: it names a roster folder with sms\ and gg\ inside)
$script:RomStoreVariables = @{ nes = 'BROKENNES_NES_ROMS'; snes = 'BROKENNES_SNES_ROMS'; gb = 'BROKENNES_GB_ROMS'; gbc = 'BROKENNES_GBC_ROMS'; gg = 'BROKENNES_GG_ROMS'; md = 'BROKENNES_MD_ROMS' }
$script:RomStoreCorpus = 'SubProjects/65-o-borked/bin/Debug/net8.0/roms'   # the NES corpus: build output, untracked, absent from a git worktree; its games are in nes\ and lib\nes\
$script:RomStoreIndex = $null

function Get-RomStoreRoot {
    # '' when there is no store on this machine (every lookup then returns the path as written)
    $r = if ($env:BROKENNES_ROMSTORE) { $env:BROKENNES_ROMSTORE } else { 'C:\BrokenNes-work\romstore' }
    if (Test-Path -LiteralPath $r -PathType Container) { return ($r -replace '/', '\').TrimEnd('\') }
    return ''
}

# The NAS fallback is explicit, never silent. A name the store lacks whose path as written is on the NAS (X:, T:, P:, \\STORAGE) is NOT
# read: one line says "ROM not in local store: <name>" (once a name) and the caller gets <store>\NOT-IN-LOCAL-STORE\<name>, a path that
# never exists, so its own "ROM not found" branch skips. BROKENNES_ALLOW_NAS=1 gives the path as written (the old behaviour).
$script:RomStoreMissFolder = 'NOT-IN-LOCAL-STORE'
$script:RomStoreTold = @{}
function Test-RomStoreNas { param([string]$Path) return [bool]($Path -match '^(?i)([XTP]:|[\\/]{2}STORAGE[\\/])') }
function Test-RomStoreMiss { param([string]$Path) return [bool]($Path -and ($Path -replace '/', '\').ToUpperInvariant().Contains('\' + $script:RomStoreMissFolder + '\')) }
function Get-RomStoreMissNote {
    # the skip reason of a path Resolve-RomStorePath / Resolve-RomStoreDir gave back as a miss
    param([string]$Path)
    return "ROM not in local store: $([System.IO.Path]::GetFileName(($Path -replace '(?i)(\.7z)#.*$', '$1'))) (the NAS is not read; BROKENNES_ALLOW_NAS=1 allows it)"
}
function Protect-RomStoreNas {
    param([string]$Path)
    if ($env:BROKENNES_ALLOW_NAS -eq '1' -or -not (Test-RomStoreNas $Path)) { return $Path }
    $piece = ''
    $p = $Path
    $m = [regex]::Match($p, '(?i)^(.*\.7z)(#.*)$')
    if ($m.Success) { $p = $m.Groups[1].Value; $piece = $m.Groups[2].Value }
    $name = [System.IO.Path]::GetFileName(($p -replace '/', '\').TrimEnd('\'))
    if (-not $script:RomStoreTold.ContainsKey($Path)) {
        $script:RomStoreTold[$Path] = $true
        Write-Host "ROM not in local store: $name   (named as $Path; skipped, the NAS is not read: BROKENNES_ALLOW_NAS=1 allows it)" -ForegroundColor Yellow
    }
    $root = Get-RomStoreRoot
    if (-not $root) { $root = if ($env:BROKENNES_ROMSTORE) { $env:BROKENNES_ROMSTORE } else { 'C:\BrokenNes-work\romstore' } }
    return ((Join-Path (Join-Path $root $script:RomStoreMissFolder) $name) + $piece)
}

function Get-RomStoreIndex {
    # index.json: original_path / also_original[] -> store_path (entries indexed in place are not in the store: left out)
    if ($null -ne $script:RomStoreIndex) { return $script:RomStoreIndex }
    $map = @{}
    $root = Get-RomStoreRoot
    $f = if ($root) { Join-Path $root 'index.json' } else { '' }
    if ($f -and (Test-Path -LiteralPath $f)) {
        try {
            foreach ($e in (Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json)) {
                if ($e.in_place -or -not $e.store_path) { continue }
                # the index was written for the default location: re-root it when BROKENNES_ROMSTORE points elsewhere
                $sp = ([string]$e.store_path) -replace '/', '\'
                $m = [regex]::Match($sp, '(?i)^C:\\BrokenNes-work\\romstore\\(.*)$')
                if ($m.Success) { $sp = Join-Path $root $m.Groups[1].Value }
                $names = @($e.original_path)
                if ($e.PSObject.Properties['also_original'] -and $e.also_original) { $names += @($e.also_original) }
                foreach ($n in $names) {
                    if (-not $n) { continue }
                    $k = ([string]$n).Replace('\', '/').ToLowerInvariant()
                    if (-not $map.ContainsKey($k)) { $map[$k] = $sp }
                }
            }
        } catch { Write-Host "RomStore: $f could not be read ($($_.Exception.Message)); only the folder rules apply" -ForegroundColor Yellow }
    }
    $script:RomStoreIndex = $map
    return $map
}

function Resolve-RomStorePath {
    <#
      A ROM path as a test names it -> the store's copy when there is one, else the path unchanged.
      'archive.7z#piece' (a version inside a Master System archive) maps the archive and keeps '#piece'.
      A path relative to the repository (the 65-o-borked corpus folder is build output and is not in a worktree) is looked up
      in the index as written.
    #>
    param([string]$Path)
    if (-not $Path) { return $Path }
    $root = Get-RomStoreRoot
    if (-not $root) { return (Protect-RomStoreNas $Path) }
    $piece = ''
    $p = $Path.Replace('\', '/')
    $m = [regex]::Match($p, '(?i)^(.*\.7z)(#.*)$')
    if ($m.Success) { $p = $m.Groups[1].Value; $piece = $m.Groups[2].Value }
    $cands = @()
    foreach ($lib in $script:RomStoreLibraries) {
        $pre = $lib[0]
        if ($p.Length -gt $pre.Length + 1 -and $p.StartsWith($pre + '/', [StringComparison]::OrdinalIgnoreCase)) {
            $rel = $p.Substring($pre.Length + 1)
            $own = if ($script:RomStoreVariables.ContainsKey($lib[1])) { [Environment]::GetEnvironmentVariable($script:RomStoreVariables[$lib[1]]) } else { $null }
            if ($own) { $cands += (Join-Path $own $rel) }
            $cands += (Join-Path $root (Join-Path $lib[1] $rel)); $cands += (Join-Path $root (Join-Path (Join-Path 'lib' $lib[1]) $rel))
            break
        }
    }
    $corpusTail = ''
    $m = [regex]::Match($p, '(?i)^(?:.*/)?' + [regex]::Escape($script:RomStoreCorpus) + '/(.+)$')
    if ($m.Success) { $corpusTail = $m.Groups[1].Value; $cands += (Join-Path $root (Join-Path 'nes' $corpusTail)); $cands += (Join-Path $root (Join-Path 'lib\nes' $corpusTail)) }
    $m = [regex]::Match($p, '(?i)^(?:.*/)?sega_roms/sms/(.+)$');  if ($m.Success) { $cands += (Join-Path $root (Join-Path 'sms\_stable' $m.Groups[1].Value)) }
    $m = [regex]::Match($p, '(?i)^(?:.*/)?sega_roster/(.+)$');    if ($m.Success) { $cands += (Join-Path $root $m.Groups[1].Value) }
    $m = [regex]::Match($p, '(?i)^T:/(.+)$');                     if ($m.Success) { $cands += (Join-Path $root (Join-Path 'user' $m.Groups[1].Value)) }
    if (-not $piece) {
        $idx = Get-RomStoreIndex
        $k = $p.ToLowerInvariant()
        if ($idx.ContainsKey($k)) { $cands += $idx[$k] }
        elseif ($corpusTail) { $k = ($script:RomStoreCorpus + '/' + $corpusTail).ToLowerInvariant(); if ($idx.ContainsKey($k)) { $cands += $idx[$k] } }
    }
    foreach ($c in $cands) {
        $c = $c -replace '/', '\'
        if (Test-Path -LiteralPath $c -PathType Leaf) { return ($c + $piece) }
    }
    return (Protect-RomStoreNas $Path)
}

function Resolve-RomStoreDir {
    # A NAS library FOLDER -> the store's mirror of it (lib\<console>: every file, original names), else <console>, else unchanged.
    # sega_roster -> the store itself (it has sms\ and gg\ with the roster names); sega_roms\sms -> sms\_stable.
    param([string]$Dir)
    if (-not $Dir) { return $Dir }
    $root = Get-RomStoreRoot
    if (-not $root) { return (Protect-RomStoreNas $Dir) }
    $p = $Dir.Replace('\', '/').TrimEnd('/')
    $cands = @()
    foreach ($lib in $script:RomStoreLibraries) {
        if ($p -ieq $lib[0]) {
            $own = if ($script:RomStoreVariables.ContainsKey($lib[1])) { [Environment]::GetEnvironmentVariable($script:RomStoreVariables[$lib[1]]) } else { $null }
            if ($own) { return $own }
        }
        if ($p -ieq $lib[0]) { $cands += (Join-Path $root (Join-Path 'lib' $lib[1])); $cands += (Join-Path $root $lib[1]); break }
    }
    if ($p -match '(?i)(^|/)sega_roster$') { $cands += $root }
    if ($p -match '(?i)(^|/)sega_roms/sms$') { $cands += (Join-Path $root 'sms\_stable') }
    $m = [regex]::Match($p, '(?i)^T:/(.+)$'); if ($m.Success) { $cands += (Join-Path $root (Join-Path 'user' $m.Groups[1].Value)) }
    foreach ($c in $cands) { if (Test-Path -LiteralPath $c -PathType Container) { return ($c -replace '/', '\') } }
    return (Protect-RomStoreNas $Dir)
}
