[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'AntarusPoFinder.MobileServer.csproj'
$output = Join-Path $PSScriptRoot 'bin\publish\win-x64'
dotnet publish $project -c Beta -r win-x64 --self-contained true -m:1 -o $output `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

$exe = Join-Path $output 'AntarusPoFinder.MobileServer.exe'
$hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
Set-Content -LiteralPath "$exe.sha256" -Value $hash -Encoding ascii
Write-Host "$exe  SHA256 $hash"
