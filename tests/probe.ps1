param([switch]$Dock, [switch]$Backdrop, [switch]$Frame, [switch]$Playback, [switch]$Live)
if ($Live -and !$Dock) { $Frame = $true }

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$wm = Join-Path $root '.config\glazewm'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $env:TEMP ("wm-probe-" + [guid]::NewGuid() + ".exe")
$entry = if ($Dock) { "DockProbe" } elseif ($Playback) { "PlaybackProbe" } elseif ($Frame) { "FrameProbe" } elseif ($Backdrop) { 'BackdropProbe' } else { 'WorkspaceProbe' }
$source = if ($Dock) { "dock-probe.cs" } elseif ($Playback) { "playback-probe.cs" } elseif ($Frame) { "frame-probe.cs" } elseif ($Backdrop) { 'backdrop-probe.cs' } else { 'workspace-probe.cs' }
try {
    [string[]]$sources = if ($Dock) {
        @("$root\.config\workspace-protocol.cs", "$root\.config\zebar\hide-bar.cs", "$root\.config\zebar\playback.cs")
    } elseif ($Playback) {
        @("$root\.config\zebar\playback.cs")
    } else {
        @("$root\.config\workspace-protocol.cs", "$wm\cycle-windows.cs", "$wm\scratchpad.cs", "$wm\gaming-workspace.cs", "$wm\overview.cs")
    }
    $refs = @()
    if ($Playback -or $Dock) { $refs = & "$root\.config\zebar\playback-refs.ps1" }
    & $csc /nologo @refs /optimize+ /reference:System.Web.Extensions.dll "/main:$entry" "/out:$out" @sources "$PSScriptRoot\$source"
    if ($LASTEXITCODE) { throw 'Probe compilation failed' }
    if ($Playback) {
        $handles = (glazewm.exe query windows | ConvertFrom-Json).data.windows.handle
        & $out $handles
    } elseif ($Live) { & $out --live } else { & $out }
    if ($LASTEXITCODE) { throw 'Probe failed' }
} finally {
    if (Test-Path $out) { Remove-Item -LiteralPath $out }
}
