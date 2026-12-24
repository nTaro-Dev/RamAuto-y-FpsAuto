# Compila las dos apps, pasa sus comprobaciones y las deja en dist\. Necesita el SDK de .NET 10.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
New-Item -ItemType Directory -Force dist | Out-Null
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /optimize /win32icon:RamAuto\RamAuto.ico /out:dist\RamAuto.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll RamAuto\RamAuto.cs
if ($LASTEXITCODE) { throw 'RamAuto no compila' }
dotnet publish FpsAuto\FpsAuto.csproj -c Release -v q --nologo --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist
if ($LASTEXITCODE) { throw 'FpsAuto no compila' }
foreach ($app in 'RamAuto', 'FpsAuto') {
    $p = Start-Process "dist\$app.exe" -ArgumentList '--test' -PassThru -Wait
    if ($p.ExitCode) { throw "$app no pasa sus comprobaciones ($($p.ExitCode))" }
}
'Listo: dist\RamAuto.exe y dist\FpsAuto.exe'
