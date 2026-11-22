# Generic game Mod Manager (Windows PowerShell 5.1+, no install needed)
#   ModManager.ps1                          interactive menu (what "Mod Manager.bat" opens)
#   ModManager.ps1 -Action List             every mod, its state and version, then the active ones
#   ModManager.ps1 -Action Enable  -Name x  install mod x into the game
#   ModManager.ps1 -Action Disable -Name x  remove mod x from the game
#   ModManager.ps1 -Action Update [-Name x] reinstall mods whose source changed (all, or just x)
#
# Everything game-specific is in modmanager.json next to this file.
# Mods live in mods\<name>\ (folders starting with _ are ignored, e.g. mods\_template).
# The manager records every file it installs in .installed.json, and only ever
# deletes files listed there: game files and other people's mods are never touched.

param(
    [ValidateSet('Menu', 'List', 'Enable', 'Disable', 'Update')]
    [string]$Action = 'Menu',
    [string]$Name
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$modsSrc = Join-Path $here 'mods'
$manifestPath = Join-Path $here '.installed.json'
$cfg = Get-Content (Join-Path $here 'modmanager.json') -Raw | ConvertFrom-Json

function Get-Opt($obj, [string]$key, $default = $null) {
    if ($obj -and ($obj.PSObject.Properties.Name -contains $key) -and $null -ne $obj.$key -and "$($obj.$key)" -ne '') { return $obj.$key }
    return $default
}

$GameName   = Get-Opt $cfg 'game' 'the game'
$InstallAs  = Get-Opt $cfg 'install_as' 'folder'          # folder | files
$Exclude    = @(Get-Opt $cfg 'exclude' @('mod.json', '*.md'))
$Processes  = @(Get-Opt $cfg 'process_names' @())

# ---------------------------------------------------------------- game folder
function Test-GameDir([string]$dir) {
    if (-not $dir -or -not (Test-Path $dir)) { return $false }
    $check = Get-Opt $cfg 'check_path'
    if ($check -and -not (Test-Path (Join-Path $dir $check))) { return $false }
    return $true
}

function Find-SteamGame([string]$appId) {
    $roots = @()
    foreach ($key in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam') {
        try {
            $p = Get-ItemProperty $key -ErrorAction Stop
            if ($p.SteamPath) { $roots += $p.SteamPath }
            if ($p.InstallPath) { $roots += $p.InstallPath }
        } catch {}
    }
    $libraries = @()
    foreach ($r in ($roots | Select-Object -Unique)) {
        $libraries += $r
        $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) {
                $libraries += $m.Groups[1].Value -replace '\\\\', '\'
            }
        }
    }
    foreach ($lib in ($libraries | Select-Object -Unique)) {
        $acf = Join-Path $lib "steamapps\appmanifest_$appId.acf"
        if (Test-Path $acf) {
            $m = [regex]::Match((Get-Content $acf -Raw), '"installdir"\s+"([^"]+)"')
            if ($m.Success) {
                $dir = Join-Path $lib ("steamapps\common\" + $m.Groups[1].Value)
                if (Test-GameDir $dir) { return (Resolve-Path $dir).Path }
            }
        }
    }
    return $null
}

function Find-GameDir {
    $fixed = Get-Opt $cfg 'game_dir'
    if ($fixed) {
        if (Test-GameDir $fixed) { return (Resolve-Path $fixed).Path }
        throw "game_dir '$fixed' in modmanager.json is not a valid $GameName folder."
    }
    $appId = Get-Opt $cfg 'steam_app_id'
    if ($appId) { $d = Find-SteamGame "$appId"; if ($d) { return $d } }
    foreach ($p in @(Get-Opt $cfg 'search_paths' @())) {
        $p = [Environment]::ExpandEnvironmentVariables($p)
        if (Test-GameDir $p) { return (Resolve-Path $p).Path }
    }
    throw "Could not find $GameName. Put its folder in ""game_dir"" in modmanager.json."
}

# ---------------------------------------------------------------- manifest (what we installed)
function Read-Manifest {
    $h = @{}
    if (Test-Path $manifestPath) {
        $j = Get-Content $manifestPath -Raw | ConvertFrom-Json
        foreach ($p in $j.PSObject.Properties) {
            $files = @{}
            foreach ($f in $p.Value.files.PSObject.Properties) { $files[$f.Name] = $f.Value }
            $h[$p.Name] = @{ version = $p.Value.version; files = $files }
        }
    }
    return $h
}

function Write-Manifest($h) {
    $json = if ($h.Count -eq 0) { '{}' } else { $h | ConvertTo-Json -Depth 6 }
    [IO.File]::WriteAllText($manifestPath, $json, (New-Object Text.UTF8Encoding $false))
}

# ---------------------------------------------------------------- mods
function Get-RelPath([string]$base, [string]$full) {
    return ($full.Substring($base.Length).TrimStart('\', '/') -replace '\\', '/')
}

function Test-Excluded([string]$rel) {
    $leaf = Split-Path $rel -Leaf
    foreach ($pat in $Exclude) { if ($rel -like $pat -or $leaf -like $pat) { return $true } }
    return $false
}

# rel path -> SHA256 for every file under $dir
function Get-FileMap([string]$dir) {
    $map = @{}
    if (-not (Test-Path $dir)) { return $map }
    $base = (Resolve-Path $dir).Path
    foreach ($f in (Get-ChildItem $base -Recurse -File -Force)) {
        $map[(Get-RelPath $base $f.FullName)] = (Get-FileHash $f.FullName -Algorithm SHA256).Hash
    }
    return $map
}

function Test-SameMap($a, $b) {
    if ($a.Count -ne $b.Count) { return $false }
    foreach ($k in $a.Keys) { if (-not $b.ContainsKey($k) -or $b[$k] -ne $a[$k]) { return $false } }
    return $true
}

# ---------------------------------------------------------------- code mods (TerraTech)
# A mod with src\*.cs is compiled into <ModFolder>.dll with the C# compiler that ships with
# Windows, and gets a <ModFolder>_bundle file (what TerraTech needs to load a local mod),
# written by tools\TTBundle.cs. Results are cached in .build\<mod>\ keyed by a hash of the
# inputs, so the same source always gives the same files (and the ON/OUTDATED check works).
# "__MOD_VERSION__" in the code is replaced by the version from mod.json.
$buildRoot = Join-Path $here '.build'

function Get-CodeSources($mod) {
    $src = Join-Path $mod.Source 'src'
    if (-not (Test-Path $src)) { return @() }
    return @(Get-ChildItem $src -Recurse -File -Filter *.cs | Sort-Object FullName)
}

function Get-CodeBuild($mod) {
    $sources = @(Get-CodeSources $mod)
    if ($sources.Count -eq 0) { return $null }
    $managed = Join-Path $script:game (Get-Opt $cfg 'managed_dir' 'TerraTechWin64_Data\Managed')
    $refs = @(Get-Opt $cfg 'code_references' @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'Assembly-CSharp.dll', 'UnityEngine.dll', 'UnityEngine.CoreModule.dll'))
    $tool = Join-Path $here 'tools\TTBundle.cs'
    $template = Join-Path $script:game (Get-Opt $cfg 'bundle_template' 'TerraTechWin64_Data\StreamingAssets\population.default')
    $version = ($mod.Version -replace '^v', '')
    # extra assemblies from mod.json "references" (paths relative to the mod folder, e.g. ../_lib/0Harmony.dll):
    # compiled against and shipped next to the mod DLL
    $extra = @(); foreach ($r in @(Get-Opt $mod.Meta 'references' @())) { $p = Join-Path $mod.Source $r; if (-not (Test-Path $p)) { throw "reference not found: $r" }; $extra += (Resolve-Path $p).Path }

    # cache key: sources, version, bundle writer, references list
    $sb = New-Object Text.StringBuilder
    foreach ($f in $sources) { [void]$sb.Append((Get-RelPath $mod.Source $f.FullName) + '=' + (Get-FileHash $f.FullName -Algorithm SHA256).Hash + ';') }
    [void]$sb.Append("version=$version;refs=$($refs -join ',');tool=" + (Get-FileHash $tool -Algorithm SHA256).Hash)
    foreach ($e in $extra) { [void]$sb.Append(";extra=" + (Get-FileHash $e -Algorithm SHA256).Hash) }
    $key = [BitConverter]::ToString((New-Object Security.Cryptography.SHA256Managed).ComputeHash([Text.Encoding]::UTF8.GetBytes($sb.ToString()))) -replace '-', ''
    $out = Join-Path $buildRoot $mod.Name
    $stamp = Join-Path $out '.key'
    if ((Test-Path $stamp) -and (Get-Content $stamp -Raw).Trim() -eq $key) { return $out }

    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    $work = Join-Path $out '.work'
    New-Item -ItemType Directory -Path $work -Force | Out-Null

    $csc = [Environment]::ExpandEnvironmentVariables((Get-Opt $cfg 'csc' '%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe'))
    if (-not (Test-Path $csc)) { throw "the C# compiler was not found at $csc (set ""csc"" in modmanager.json)" }
    $files = @()
    foreach ($f in $sources) {
        $copy = Join-Path $work (Get-RelPath $mod.Source $f.FullName)
        $parent = Split-Path $copy -Parent
        if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        [IO.File]::WriteAllText($copy, ((Get-Content $f.FullName -Raw) -replace '__MOD_VERSION__', $version), (New-Object Text.UTF8Encoding $false))
        $files += $copy
    }
    $cscArgs = @('/noconfig', '/nologo', '/nostdlib+', '/target:library', '/optimize+', '/nowarn:1685', "/out:$(Join-Path $out ($mod.Name + '.dll'))")
    foreach ($r in $refs) { $cscArgs += "/r:$(Join-Path $managed $r)" }
    foreach ($e in $extra) { $cscArgs += "/r:$e" }
    $log = & $csc @cscArgs @files 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        $first = ($log -split "`r?`n" | Where-Object { $_ -match 'error' } | Select-Object -First 1)
        throw "C# compile failed: $($first -replace '^.*?\\src\\', 'src\')"
    }

    if (-not ('TTBundle' -as [type])) { Add-Type -TypeDefinition (Get-Content $tool -Raw) -Language CSharp }
    if (-not (Test-Path $template)) { throw "bundle_template not found: $template" }
    [TTBundle]::Build($template, (Join-Path $out ($mod.Name + '_bundle')), $mod.Name)

    foreach ($e in $extra) { Copy-Item $e (Join-Path $out (Split-Path $e -Leaf)) }
    Remove-Item $work -Recurse -Force
    [IO.File]::WriteAllText($stamp, $key)
    return $out
}

# The installable copy of a mod: its files minus the excluded ones (mod.json, docs, src\...),
# plus the compiled DLL and bundle for code mods.
function Build-Mod($mod, [string]$outDir) {
    if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
    New-Item -ItemType Directory -Path $outDir | Out-Null
    $base = (Resolve-Path $mod.Source).Path
    foreach ($f in (Get-ChildItem $base -Recurse -File -Force)) {
        $rel = Get-RelPath $base $f.FullName
        if (Test-Excluded $rel) { continue }
        $dest = Join-Path $outDir $rel
        $parent = Split-Path $dest -Parent
        if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        Copy-Item $f.FullName $dest
    }
    $built = Get-CodeBuild $mod
    if ($built) {
        Get-ChildItem $built -File | Where-Object { $_.Name -ne '.key' } | ForEach-Object { Copy-Item $_.FullName (Join-Path $outDir $_.Name) }
    }
}

function Get-SourceVersion([string]$dir, $meta) {
    $v = Get-Opt $meta 'version'
    if (-not $v) {
        $file = Get-Opt $cfg 'version_file'
        $rx = Get-Opt $cfg 'version_regex'
        if ($file -and $rx -and (Test-Path (Join-Path $dir $file))) {
            $m = [regex]::Match((Get-Content (Join-Path $dir $file) -Raw), $rx)
            if ($m.Success) { $v = $m.Groups[1].Value }
        }
    }
    if ($v) { return "v$v" } else { return 'v?' }
}

function Get-Mods {
    $list = @()
    if (-not (Test-Path $modsSrc)) { return $list }
    foreach ($d in (Get-ChildItem $modsSrc -Directory | Where-Object { $_.Name -notlike '_*' } | Sort-Object Name)) {
        $meta = $null; $problem = $null
        $metaFile = Join-Path $d.FullName 'mod.json'
        if (Test-Path $metaFile) {
            try { $meta = Get-Content $metaFile -Raw | ConvertFrom-Json } catch { $problem = 'mod.json is not valid JSON' }
        }
        $mod = [pscustomobject]@{
            Name    = $d.Name
            Display = (Get-Opt $meta 'display' $d.Name)
            Version = (Get-SourceVersion $d.FullName $meta)
            Source  = $d.FullName
            Problem = $problem
            Meta    = $meta
        }
        if (-not $mod.Problem -and (Get-CodeSources $mod).Count -gt 0) {
            try { [void](Get-CodeBuild $mod) } catch { $mod.Problem = "$($_.Exception.Message)" }
        } elseif (-not $mod.Problem) {
            $files = @(Get-ChildItem $d.FullName -Recurse -File -Force | Where-Object { -not (Test-Excluded (Get-RelPath $d.FullName $_.FullName)) })
            if ($files.Count -eq 0) { $mod.Problem = 'no files to install' }
        }
        $list += $mod
    }
    return $list
}

function Get-TargetRoot($mod) {
    if ($InstallAs -eq 'files') { return $script:gameMods }
    return (Join-Path $script:gameMods $mod.Name)
}

# State of one mod: OFF, ON, OUTDATED, MODIFIED, CONFLICT (BROKEN is decided in Get-Mods)
function Get-State($mod, $manifest) {
    $root = Get-TargetRoot $mod
    $tmp = Join-Path ([IO.Path]::GetTempPath()) "modmanager-$PID-$($mod.Name)"
    Build-Mod $mod $tmp
    $fresh = Get-FileMap $tmp
    Remove-Item $tmp -Recurse -Force
    $entry = $manifest[$mod.Name]

    if (-not $entry) {
        if ($InstallAs -eq 'folder' -and (Test-Path $root)) {
            return @{ State = 'CONFLICT'; Note = "the game already has a '$($mod.Name)' folder this manager did not install; not touching it" }
        }
        if ($InstallAs -eq 'files') {
            foreach ($rel in $fresh.Keys) {
                foreach ($other in $manifest.Keys) {
                    if ($manifest[$other].files.ContainsKey($rel)) { return @{ State = 'CONFLICT'; Note = "file $rel belongs to mod '$other'" } }
                }
                if (Test-Path (Join-Path $root $rel)) { return @{ State = 'CONFLICT'; Note = "file $rel already exists in the game; not touching it" } }
            }
        }
        return @{ State = 'OFF'; Note = '' }
    }

    $missing = 0; $changed = 0
    foreach ($rel in $entry.files.Keys) {
        $p = Join-Path $root $rel
        if (-not (Test-Path $p)) { $missing++ }
        elseif ((Get-FileHash $p -Algorithm SHA256).Hash -ne $entry.files[$rel]) { $changed++ }
    }
    if ($missing -eq $entry.files.Count) {
        return @{ State = 'OFF'; Note = 'its files were removed outside the manager (game update or verify?)'; Stale = $true }
    }
    if ($missing -or $changed) {
        return @{ State = 'MODIFIED'; Note = "installed $($entry.version), but its files were changed in the game; U reinstalls it" }
    }
    if (Test-SameMap $fresh $entry.files) { return @{ State = 'ON'; Note = '' } }
    return @{ State = 'OUTDATED'; Note = "installed $($entry.version), the mod changed since; U updates it" }
}

function Test-GameRunning {
    foreach ($p in $Processes) {
        if (Get-Process -Name $p -ErrorAction SilentlyContinue) {
            Write-Host "$GameName is running. Quit the game first." -ForegroundColor Yellow
            return $true
        }
    }
    return $false
}

function Find-Mod([string]$n) {
    $m = Get-Mods | Where-Object { $_.Name -eq $n }
    if (-not $m) { throw "No mod named '$n' in mods\. Run with -Action List to see them." }
    return $m
}

# ---------------------------------------------------------------- actions
function Remove-Owned($mod, $entry) {
    $root = Get-TargetRoot $mod
    foreach ($rel in $entry.files.Keys) {
        $p = Join-Path $root $rel
        if (Test-Path $p) { Remove-Item $p -Force }
        # prune folders left empty, never above the mod's root / the game's mods folder
        $dir = Split-Path $p -Parent
        while ($dir.Length -gt $root.Length -and (Test-Path $dir) -and -not (Get-ChildItem $dir -Force)) {
            Remove-Item $dir -Force
            $dir = Split-Path $dir -Parent
        }
    }
    if ($InstallAs -eq 'folder' -and (Test-Path $root) -and -not (Get-ChildItem $root -Force)) { Remove-Item $root -Force }
}

function Enable-Mod($mod) {
    if ($mod.Problem) { Write-Host "$($mod.Display): cannot enable, $($mod.Problem)." -ForegroundColor Red; return }
    $manifest = Read-Manifest
    $s = Get-State $mod $manifest
    if ($s.State -eq 'CONFLICT') { Write-Host "$($mod.Display): $($s.Note)." -ForegroundColor Red; return }
    if ($manifest.ContainsKey($mod.Name)) {
        $old = $manifest[$mod.Name].version
        Remove-Owned $mod $manifest[$mod.Name]
        $manifest.Remove($mod.Name)
        if (-not $s.Stale) { Write-Host "  removed installed $($mod.Display) $old" }
    }
    $root = Get-TargetRoot $mod
    $tmp = Join-Path ([IO.Path]::GetTempPath()) "modmanager-$PID-$($mod.Name)"
    Build-Mod $mod $tmp
    $map = Get-FileMap $tmp
    foreach ($rel in $map.Keys) {
        $dest = Join-Path $root $rel
        $parent = Split-Path $dest -Parent
        if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        Copy-Item (Join-Path $tmp $rel) $dest -Force
    }
    Remove-Item $tmp -Recurse -Force
    $manifest[$mod.Name] = @{ version = $mod.Version; files = $map }
    Write-Manifest $manifest
    Write-Host "$($mod.Display) $($mod.Version) is now ON." -ForegroundColor Green
}

function Disable-Mod($mod) {
    $manifest = Read-Manifest
    if (-not $manifest.ContainsKey($mod.Name)) {
        $s = Get-State $mod $manifest
        if ($s.State -eq 'CONFLICT') { Write-Host "$($mod.Display): $($s.Note)." -ForegroundColor Red }
        else { Write-Host "$($mod.Display) was already OFF." -ForegroundColor Green }
        return
    }
    $old = $manifest[$mod.Name].version
    Remove-Owned $mod $manifest[$mod.Name]
    $manifest.Remove($mod.Name)
    Write-Manifest $manifest
    Write-Host "$($mod.Display) $old is now OFF." -ForegroundColor Green
}

function Show-List([switch]$Numbered) {
    $mods = @(Get-Mods)
    $manifest = Read-Manifest
    $active = @()
    Write-Host ""
    Write-Host "Game: $script:game" -ForegroundColor DarkGray
    Write-Host ""
    $i = 0
    foreach ($m in $mods) {
        $i++
        $prefix = if ($Numbered) { "[$i] " } else { "" }
        if ($m.Problem) {
            Write-Host ("{0}{1,-28} {2,-9} {3,-8} {4}" -f $prefix, $m.Display, 'BROKEN', $m.Version, $m.Problem) -ForegroundColor Red
            if ($manifest.ContainsKey($m.Name)) { $active += "$($m.Display) $($manifest[$m.Name].version) (older build, still installed)" }
            continue
        }
        $s = Get-State $m $manifest
        $color = switch ($s.State) { 'ON' { 'Green' } 'OUTDATED' { 'Yellow' } 'MODIFIED' { 'Yellow' } 'CONFLICT' { 'Red' } default { 'Gray' } }
        if ($s.State -ne 'OFF' -and $s.State -ne 'CONFLICT') { $active += "$($m.Display) $($manifest[$m.Name].version)" }
        Write-Host ("{0}{1,-28} {2,-9} {3,-8} {4}" -f $prefix, $m.Display, $s.State, $m.Version, $s.Note) -ForegroundColor $color
    }
    if ($mods.Count -eq 0) { Write-Host "No mods in $modsSrc" -ForegroundColor Yellow }
    Write-Host ""
    if ($active.Count) { Write-Host ("Active in the game: " + ($active -join ', ')) -ForegroundColor Cyan }
    else { Write-Host "Active in the game: none" -ForegroundColor Cyan }

    # things in the game's mods folder that this manager did not install
    if (Test-Path $script:gameMods) {
        $owned = @{}
        foreach ($k in $manifest.Keys) {
            if ($InstallAs -eq 'folder') { $owned[$k] = $true }
            else { foreach ($rel in $manifest[$k].files.Keys) { $owned[($rel -split '/')[0]] = $true } }
        }
        $others = Get-ChildItem $script:gameMods -Force | Where-Object { -not $owned.ContainsKey($_.Name) } | ForEach-Object { $_.Name }
        if ($others) { Write-Host ("Also in the game's mods folder (not managed here): " + ($others -join ', ')) -ForegroundColor DarkGray }
    }
    Write-Host ""
    return $mods
}

function Update-Mods([string]$only) {
    $n = 0
    $manifest = Read-Manifest
    foreach ($m in (Get-Mods)) {
        if ($only -and $m.Name -ne $only) { continue }
        if ($m.Problem) { continue }
        $state = (Get-State $m $manifest).State
        if ($state -eq 'OUTDATED' -or $state -eq 'MODIFIED') { Enable-Mod $m; $n++; $manifest = Read-Manifest }
    }
    if ($n -eq 0) { Write-Host "Nothing to update." -ForegroundColor Green }
}

function Show-Menu {
    while ($true) {
        Clear-Host
        Write-Host "=== $GameName Mod Manager ===" -ForegroundColor Cyan
        $mods = @(Show-List -Numbered)
        Write-Host "Type a number to turn that mod ON/OFF, U to update changed mods, R to refresh, Q to quit."
        $choice = "$(Read-Host 'Choice')".Trim()
        if ($choice -match '^[qQ]$') { return }
        if ($choice -match '^[rR]$' -or $choice -eq '') { continue }
        if (Test-GameRunning) { Read-Host "Press Enter" | Out-Null; continue }
        if ($choice -match '^[uU]$') {
            Update-Mods
        } elseif ($choice -match '^\d+$' -and [int]$choice -ge 1 -and [int]$choice -le $mods.Count) {
            $m = $mods[[int]$choice - 1]
            $state = (Get-State $m (Read-Manifest)).State
            if ($state -eq 'OFF') { Enable-Mod $m } else { Disable-Mod $m }
        } else {
            Write-Host "Unknown choice '$choice'." -ForegroundColor Yellow
        }
        Read-Host "Press Enter to continue" | Out-Null
    }
}

# ---------------------------------------------------------------- main
$script:game = Find-GameDir
$script:gameMods = Join-Path $script:game (Get-Opt $cfg 'mods_dir' 'Mods')
if (-not (Test-Path $script:gameMods)) {
    if (Get-Opt $cfg 'create_mods_dir' $false) { New-Item -ItemType Directory -Path $script:gameMods -Force | Out-Null }
    elseif ($Action -ne 'List' -and $Action -ne 'Menu') { throw "Mods folder not found: $script:gameMods" }
}

switch ($Action) {
    'Menu'    { Show-Menu }
    'List'    { Show-List | Out-Null }
    'Enable'  { if (-not $Name) { throw "-Name is required" }; if (Test-GameRunning) { exit 2 }; Enable-Mod (Find-Mod $Name) }
    'Disable' { if (-not $Name) { throw "-Name is required" }; if (Test-GameRunning) { exit 2 }; Disable-Mod (Find-Mod $Name) }
    'Update'  { if (Test-GameRunning) { exit 2 }; Update-Mods $Name }
}
