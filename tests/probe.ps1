param([switch]$Backdrop, [switch]$Frame, [switch]$Live)
if ($Live) { $Frame = $true }

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$wm = Join-Path $root '.config\glazewm'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $env:TEMP ("wm-probe-" + [guid]::NewGuid() + ".exe")
$entry = if ($Frame) { "FrameProbe" } elseif ($Backdrop) { 'BackdropProbe' } else { 'WorkspaceProbe' }
$source = if ($Frame) { "frame-probe.cs" } elseif ($Backdrop) { 'backdrop-probe.cs' } else { 'workspace-probe.cs' }
try {
    & $csc /nologo /optimize+ /reference:System.Web.Extensions.dll "/main:$entry" "/out:$out" `
        "$root\.config\workspace-protocol.cs" "$wm\cycle-windows.cs" "$wm\scratchpad.cs" `
        "$wm\gaming-workspace.cs" "$wm\overview.cs" "$PSScriptRoot\$source"
    if ($LASTEXITCODE) { throw 'Probe compilation failed' }
    if ($Live) { & $out --live } else { & $out }
    if ($LASTEXITCODE) { throw 'Probe failed' }
} finally {
    if (Test-Path $out) { Remove-Item -LiteralPath $out }
}
