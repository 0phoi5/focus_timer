$ErrorActionPreference = "Stop"

$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path $csc)) {
    throw "The .NET Framework C# compiler was not found."
}

$wpf = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\v3.0"
if (-not (Test-Path "$wpf\PresentationFramework.dll")) {
    throw "The Windows WPF reference assemblies were not found."
}

& $csc /nologo /target:winexe /optimize+ `
    /out:"$PSScriptRoot\FocusTimer.exe" `
    /win32manifest:"$PSScriptRoot\app.manifest" `
    /reference:"$wpf\PresentationCore.dll" `
    /reference:"$wpf\PresentationFramework.dll" `
    /reference:"$wpf\WindowsBase.dll" `
    "$PSScriptRoot\Program.cs"

if ($LASTEXITCODE -ne 0) {
    throw "Focus Timer failed to build."
}
Write-Host "Built $PSScriptRoot\FocusTimer.exe"
