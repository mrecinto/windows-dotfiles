# Run with Windows PowerShell from a checkout on a Windows drive.
[CmdletBinding()]
param([switch]$WmOnly, [string]$GlazeCli = (Get-Command glazewm.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source)

$ErrorActionPreference = 'Stop'
$config = Join-Path $PSScriptRoot '.config'
$wm = Join-Path $config 'glazewm'
$bar = Join-Path $config 'zebar'
$csc = Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'csc.exe'
if (!(Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
}
$paths = [ordered]@{
    cli = (Get-Item -LiteralPath $GlazeCli).FullName
    cycle = Join-Path $wm 'cycle-windows.exe'
    desktop = Join-Path $bar 'watch-virtual-desktop.exe'
    hide = Join-Path $bar 'hide-bar.exe'
    wallpaper = Join-Path $bar 'wallpaper.ps1'
    theme = Join-Path $bar 'theme.ps1'
}

# Keep exact program and argument allowlists, even for paths with regex characters.
$pack = Get-Content -Raw -LiteralPath (Join-Path $bar 'zpack.template.json') | ConvertFrom-Json
foreach ($command in $pack.widgets[0].privileges.shellCommands) {
    if ($command.program -eq 'powershell.exe') {
        $escaped = [regex]::Escape($bar).Replace('\ ', ' ')
        $command.argsRegex = $command.argsRegex.Replace('@ZEBAR@', $escaped)
    } else {
        if (!$paths.Contains($command.program)) { throw "Unknown helper $($command.program)" }
        $command.program = $paths[$command.program]
    }
}
$yaml = Get-Content -Raw -LiteralPath (Join-Path $wm 'config.template.yaml')
# The digit row maps 1..9 and 0 to slots 1..10. Win+Tab opens the overview.
$numbered = foreach ($index in 0,1) {
    $prefix = @('L','R')[$index]
    foreach ($slot in 1..10) {
        "  - name: '$prefix$slot'`n    bind_to_monitor: $index"
    }
}
function Get-SlotBindings([string]$Modifier, [string]$Option) {
    foreach ($slot in 1..10) {
        $key = $slot % 10
        "  - commands: ['shell-exec `"@CONFIG@/glazewm/cycle-windows.exe`" $Option$slot']`n    bindings: ['alt+$Modifier+$key']"
    }
}
$yaml = $yaml.Replace('@NUMBERED_WORKSPACES@', ($numbered -join "`n"))
$yaml = $yaml.Replace('@SEND_BINDINGS@', ((Get-SlotBindings 'shift' '--send ') -join "`n"))
$yaml = $yaml.Replace('@MOVE_BINDINGS@', ((Get-SlotBindings 'control' '') -join "`n"))
# GlazeWM rejects a quoted executable token with no internal spaces.
if ($config -notmatch '\s') {
    $yaml = $yaml -replace '"(@CONFIG@/[^"]+\.exe)"', '$1'
}
$yaml = $yaml.Replace('@CONFIG@', $config.Replace('\','/').Replace("'", "''"))
$utf8 = New-Object System.Text.UTF8Encoding($false)
$stage = New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid().ToString()))
function Build-Helper([string]$Name, [string[]]$Sources, [string]$Target = 'winexe') {
    $out = Join-Path $stage.FullName $Name
    $refs = @()
    if ($Name -eq 'hide-bar.exe') { $refs = & "$bar\playback-refs.ps1" }
    & $csc /nologo @refs /optimize+ /reference:System.Web.Extensions.dll "/target:$Target" "/out:$out" "$config\workspace-protocol.cs" @Sources
    if ($LASTEXITCODE) { throw "Compilation failed for $Name" }
}

try {
    Build-Helper 'cycle-windows.exe' @("$wm\cycle-windows.cs", "$wm\scratchpad.cs", "$wm\gaming-workspace.cs", "$wm\overview.cs")
    if ($WmOnly) {
        Copy-Item "$stage\cycle-windows.exe" "$wm\scratchpad-host.exe" -Force
        Copy-Item "$stage\cycle-windows.exe" $paths.cycle -Force
        [IO.File]::WriteAllText("$wm\config.yaml", $yaml, $utf8)
        return
    }
    Build-Helper 'watch-virtual-desktop.exe' @("$bar\watch-virtual-desktop.cs") 'exe'
    Build-Helper 'hide-bar.exe' @("$bar\hide-bar.cs", "$bar\playback.cs")
    Copy-Item "$stage\cycle-windows.exe" "$wm\scratchpad-host.exe" -Force
    foreach ($name in 'cycle','desktop','hide') {
        Copy-Item (Join-Path $stage.FullName (Split-Path $paths[$name] -Leaf)) $paths[$name] -Force
    }
    [IO.File]::WriteAllText("$bar\paths.js", "export const paths = $(ConvertTo-Json $paths -Compress);`n", $utf8)
    [IO.File]::WriteAllText("$bar\zpack.json", ($pack | ConvertTo-Json -Depth 20), $utf8)
    [IO.File]::WriteAllText("$wm\config.yaml", $yaml, $utf8)
} finally {
    Remove-Item -LiteralPath $stage.FullName -Recurse -Force
}
