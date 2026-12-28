[CmdletBinding()]
param(
    [switch]$NoShortcut, # Legacy callers may still pass this. No links are created.
    [string]$DesktopDirectory = [Environment]::GetFolderPath('DesktopDirectory'),
    [string]$PythonPath = (Join-Path $HOME '.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe')
)
$ErrorActionPreference='Stop'

function Remove-LegacyParallelShortcut([string]$Folder, [string]$Launcher) {
    if([string]::IsNullOrWhiteSpace($Folder)){return $false}
    $path=Join-Path $Folder 'Codex 子代理并行模式.lnk'
    if(!(Test-Path -LiteralPath $path -PathType Leaf)){return $false}
    $item=Get-Item -LiteralPath $path -Force
    if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){return $false}
    # Inspect only the original installer's link. Preserve unrelated and unreadable files.
    try {
        $shell=New-Object -ComObject Shell.Application
        $entry=$shell.NameSpace($item.DirectoryName).ParseName($item.Name)
        if(!$entry.IsLink -or $entry.GetLink.Path -ne $Launcher){return $false}
    } catch {return $false}
    Remove-Item -LiteralPath $item.FullName
    return $true
}

function Test-ParallelPackage([string]$Folder) {
    foreach($name in $files){
        $target=Join-Path $Folder $name
        if(!(Test-Path -LiteralPath $target -PathType Leaf) -or
           (Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath "$source\$name").Hash){return $false}
    }
    return $true
}

$root=Join-Path $env:LOCALAPPDATA 'CodexParallelMode'
$codexHome=if(-not [string]::IsNullOrWhiteSpace($env:CODEX_HOME)) {$env:CODEX_HOME} else {Join-Path $HOME '.codex'}
$codexHome=(Resolve-Path -LiteralPath $codexHome).Path
$cliPath=(Get-Command codex.exe -CommandType Application | Select-Object -First 1).Source
if(!(Test-Path -LiteralPath $pythonPath)){throw 'Codex Python runtime unavailable'}
$source=Join-Path $PSScriptRoot 'plugins\parallel-mode'
$destination=Join-Path $root 'plugins\parallel-mode'
$program=Get-Item -LiteralPath "$source\ParallelMode.exe" -ErrorAction SilentlyContinue
if(!$program -or ((Test-Path -LiteralPath "$PSScriptRoot\src") -and
    (Get-ChildItem -LiteralPath "$PSScriptRoot\src" -File -Filter '*.cs' |
        Where-Object LastWriteTimeUtc -GT $program.LastWriteTimeUtc))){
    & "$PSScriptRoot\build.ps1"
}
$version=(Get-Content -LiteralPath "$source\plugin.json" -Raw -Encoding utf8 | ConvertFrom-Json).version
$cache=Join-Path $codexHome "plugins\cache\local-parallel\parallel-mode\$version"
# A locked legacy program must fail before the new manifest is advertised.
$files='ParallelMode.exe','mcp.json','mode.py','assets\parallel.ico','assets\parallel.png','plugin.json'
if((Test-Path -LiteralPath $root) -and !(Test-Path -LiteralPath "$root\.agents\plugins\marketplace.json")){throw "Existing folder not owned by this installer: $root"}
$manifest=Join-Path $PSScriptRoot '.agents\plugins\marketplace.json'
if(Test-Path -LiteralPath "$root\.agents\plugins\marketplace.json"){
    if((Get-FileHash -LiteralPath "$root\.agents\plugins\marketplace.json").Hash -ne (Get-FileHash -LiteralPath $manifest).Hash){throw 'Existing marketplace conflicts with package.'}
}
# Reuse a registered local marketplace. Re-adding it rewrites the user's config.
$markets=& $cliPath plugin marketplace list --json | ConvertFrom-Json
if($LASTEXITCODE){throw 'Could not read Codex marketplaces.'}
$market=$markets.marketplaces | Where-Object name -EQ 'local-parallel'
if($market -and $market.root -ne $root){throw 'Existing local-parallel marketplace belongs to a different folder.'}
$checkpoint=Join-Path $codexHome ("backups\parallel-mode-install\"+(Get-Date -Format 'yyyyMMdd-HHmmss-ffff'))
New-Item -Path $checkpoint -ItemType Directory -Force | Out-Null
foreach($file in 'config.toml','AGENTS.md','AGENTS.override.md'){
    if(Test-Path -LiteralPath "$codexHome\$file"){Copy-Item -LiteralPath "$codexHome\$file" -Destination $checkpoint}
}
New-Item -Path "$root\.agents\plugins","$destination\assets" -ItemType Directory -Force | Out-Null
Copy-Item -LiteralPath $manifest -Destination "$root\.agents\plugins"
foreach($name in $files){
    $to=Join-Path $destination $name
    $from=Join-Path $source $name
    if(!(Test-Path -LiteralPath $to) -or (Get-FileHash -LiteralPath $to).Hash -ne (Get-FileHash -LiteralPath $from).Hash){
        Copy-Item -LiteralPath $from -Destination $to
    }
}
if(!$market){
    $added=& $cliPath plugin marketplace add $root --json | ConvertFrom-Json
    if($LASTEXITCODE -or $added.marketplaceName -ne 'local-parallel'){throw "Marketplace add failed. Original config saved to $checkpoint"}
}
$registered=$false
if($market -and (Test-Path -LiteralPath "$checkpoint\config.toml")){
    $query='import pathlib,sys,tomllib; print(int("parallel-mode@local-parallel" in tomllib.loads(pathlib.Path(sys.argv[1]).read_text("utf-8-sig")).get("plugins", {})))'
    $registered=(& $pythonPath -I -B -X utf8 -c $query "$checkpoint\config.toml") -eq '1'
    if($LASTEXITCODE){throw 'Cannot read existing plugin settings.'}
}
# A running same-version MCP executable can lock the cache on Windows.
if(!$registered -or !(Test-ParallelPackage $cache)){
    # On Windows the old executable stays locked while the CLI prunes other
    # cached files. Keep the matching helper readable for live stdio sessions.
    # Release the file handles immediately after the upgrade. No process reset.
    $held=[Collections.Generic.List[IO.FileStream]]::new()
    try {
        $cacheRoot=Split-Path -Parent $cache
        $running=@(Get-Process -Name ParallelMode -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty Path -ErrorAction SilentlyContinue |
            Where-Object {$_} | Sort-Object -Unique)
        foreach($path in $running){
            $dir=Split-Path -Parent $path
            if($dir -eq $cache -or (Split-Path -Parent $dir) -ne $cacheRoot -or
                (Split-Path -Leaf $path) -ne 'ParallelMode.exe'){continue}
            $helper=Join-Path $dir 'mode.py'
            if(Test-Path -LiteralPath $helper -PathType Leaf){
                $held.Add([IO.File]::Open($helper,'Open','Read','Read'))
            }
        }
        $installed=& $cliPath plugin add parallel-mode@local-parallel --json | ConvertFrom-Json
        if($LASTEXITCODE -or $installed.version -ne $version -or $installed.installedPath -ne $cache){
            throw "Plugin install failed. Original config saved to $checkpoint"
        }
    } finally {
        foreach($file in $held){$file.Dispose()}
    }
    if($registered){
        # Codex 'plugin add' enables disabled plugins and normalizes CRLF.
        # Restore only these known edits, checking for concurrent changes.
        $preserve=@'
from pathlib import Path
import os, sys, tomllib
sys.path.insert(0, sys.argv[1])
import mode
old, cfg = map(Path, sys.argv[2:])
before, after = mode.read(old), mode.read(cfg)
if before != after:
    normalized = before.replace(b"\r\n", b"\n")
    if normalized != after:
        expected = tomllib.loads(before.decode("utf-8-sig"))
        current = tomllib.loads(after.decode("utf-8-sig"))
        plugin = expected["plugins"]["parallel-mode@local-parallel"]
        if plugin.get("enabled") is not False:
            sys.exit("Unexpected config change during upgrade.")
        plugin["enabled"] = True
        pos = len(os.path.commonprefix((normalized, after)))
        if (current != expected or normalized[pos:pos+5] != b"false"
                or normalized[:pos] + b"true" + normalized[pos+5:] != after):
            sys.exit("Concurrent config change during upgrade.")
    mode.replace(cfg, after, before)
'@
        & $pythonPath -I -B -X utf8 -c $preserve $source "$checkpoint\config.toml" "$codexHome\config.toml"
        if($LASTEXITCODE){throw "Could not restore prior settings safely. Original config saved to $checkpoint"}
    }
}
if(!(Test-ParallelPackage $cache)){throw "Unexpected installed copy: $cache"}
$status=& $pythonPath -I -B -X utf8 "$destination\mode.py" status | ConvertFrom-Json
if($LASTEXITCODE){throw $status.error}
if(!$registered -and $status.mode -eq 'unset'){
    $status=& $pythonPath -I -B -X utf8 "$destination\mode.py" auto | ConvertFrom-Json
    if($LASTEXITCODE){throw $status.error}
}
$removed=Remove-LegacyParallelShortcut $DesktopDirectory "$destination\ParallelMode.exe"
[pscustomobject]@{Installed=$cache;Launcher="$destination\ParallelMode.exe";RemovedLegacyShortcut=$removed;BeforePlugin=$checkpoint;Mode=$status.mode}
