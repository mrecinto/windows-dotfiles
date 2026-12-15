$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$wm = Join-Path $root '.config\glazewm'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $env:TEMP ("wm-probe-" + [guid]::NewGuid() + ".exe")
try {
    & $csc /nologo /optimize+ /reference:System.Web.Extensions.dll /main:WorkspaceProbe "/out:$out" `
        "$root\.config\workspace-protocol.cs" "$wm\cycle-windows.cs" "$wm\scratchpad.cs" `
        "$wm\gaming-workspace.cs" "$PSScriptRoot\workspace-probe.cs"
    if ($LASTEXITCODE) { throw 'Probe compilation failed' }
    & $out
    if ($LASTEXITCODE) { throw 'Monitor probe failed' }
} finally {
    if (Test-Path $out) { Remove-Item -LiteralPath $out }
}
