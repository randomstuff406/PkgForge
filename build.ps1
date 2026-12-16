<#
  Builds the single-file PkgForge.exe into .\dist and runs the tests.

  .\build.ps1                 # tests + release exe
  .\build.ps1 -SkipTests
  .\build.ps1 -RuntimePackVersion 10.0.15   # pin the .NET runtime pack (useful for offline builds)
#>
param(
    [switch]$SkipTests,
    [string]$RuntimePackVersion = ""
)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if (-not $SkipTests) {
    dotnet build tests/PkgForge.Tests/PkgForge.Tests.csproj -c Release -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Test project failed to build." }
    & "$PSScriptRoot/artifacts/bin/PkgForge.Tests/release/PkgForge.Tests.exe"
    if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
}

$publish = @("publish", "src/App/PkgForge.App.csproj", "-c", "Release", "-o", "dist", "-nologo", "-v", "q")
if ($RuntimePackVersion) { $publish += "-p:RuntimePackVersion=$RuntimePackVersion" }
dotnet @publish
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }
# The single-file publish does not copy the leaked Sony publishing tools next to the exe, so copy
# them here (SdkTools finds them in the tools folder next to the app). Remove the destination first
# so a re-run does not nest the folder inside itself.
Remove-Item "dist/tools" -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item "src/App/tools/orbis-pub" "dist/tools/orbis-pub" -Recurse -Force
Copy-Item "src/App/tools/prospero-pub" "dist/tools/prospero-pub" -Recurse -Force
Get-Item dist/PkgForge.exe | Format-List Name, Length, LastWriteTime
