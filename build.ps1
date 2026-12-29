# Runs the tests and publishes a single-file YouBU.exe to .\dist (needs the .NET 8 SDK).
param([switch]$SkipTests, [string]$Output = "$PSScriptRoot\dist")
$ErrorActionPreference = 'Stop'
if (-not (Test-Path "$PSScriptRoot\client_secret.json")) { Write-Warning 'No client_secret.json: this build will ask every user for a Google key.' }
if (-not $SkipTests) {
    dotnet test "$PSScriptRoot\tests\YouBU.Tests" --nologo
    if ($LASTEXITCODE) { throw 'Tests failed' }
}
dotnet publish "$PSScriptRoot\src\YouBU" -c Release -p:PublishSingleFile=true -o $Output --nologo
if ($LASTEXITCODE) { throw 'Publish failed' }
Write-Host "Ready: $Output\YouBU.exe"
