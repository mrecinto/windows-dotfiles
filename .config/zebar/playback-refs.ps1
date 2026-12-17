# Native Windows media session metadata is projected through these .NET Framework references.
$framework = Split-Path $csc
"/reference:$framework\System.Runtime.dll"
"/reference:$framework\System.Runtime.WindowsRuntime.dll"
"/reference:$env:WINDIR\System32\WinMetadata\Windows.Foundation.winmd"
"/reference:$env:WINDIR\System32\WinMetadata\Windows.Media.winmd"
"/reference:$framework\WPF\UIAutomationClient.dll"
"/reference:$framework\WPF\UIAutomationTypes.dll"
"/reference:$framework\WPF\WindowsBase.dll"
