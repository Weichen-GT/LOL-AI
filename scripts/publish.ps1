# Builds a self-contained win-x64 LOL-AI into .\publish (no .NET install needed on the target PC)
# and prints the SHA-256 of the executable. Usage: powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "publish"
dotnet publish (Join-Path $root "src/LolAi.Windows/LolAi.Windows.csproj") -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
$exe = Join-Path $out "LolAi.Windows.exe"
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash
Set-Content -Path (Join-Path $out "LolAi.Windows.exe.sha256") -Value "$hash  LolAi.Windows.exe" -Encoding ascii
Write-Output "Published $exe"
Write-Output "SHA-256 $hash"
Write-Output "Run: `"$exe`" --live   (requires Windows 11/10 with Simplified Chinese OCR installed)"
