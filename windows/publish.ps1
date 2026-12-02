# Builds the Windows agent. Run in PowerShell on Windows (or pwsh anywhere) from the windows/ folder.
#   .\publish.ps1                -> self-contained single exe for x64 (no .NET install needed, ~250 MB)
#   .\publish.ps1 -Rid win-arm64 -> for ARM64 PCs
#   .\publish.ps1 -FrameworkDependent -> small exe; requires ".NET Desktop Runtime 10" on the PC
param([string]$Rid = "win-x64", [switch]$FrameworkDependent)
$sc = if ($FrameworkDependent) { "false" } else { "true" }
dotnet publish src/PrinterShare.Agent.Windows -c Release -r $Rid --self-contained $sc `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "../artifacts/$Rid"
Write-Host "Output: ../artifacts/$Rid/PrinterShareAgent.exe"
