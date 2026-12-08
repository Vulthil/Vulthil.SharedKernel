# Merges the Cobertura files of a test run into the HTML coverage report and
# the coverage badge. eng/coverage.ps1 calls it after a run of all test groups,
# and ci.yml calls it with the files of its test jobs.

param(
    # The Cobertura files to merge, as a ReportGenerator file pattern.
    [string]$Reports = '**/TestResults/*.cobertura.xml'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

dotnet tool restore

dotnet reportgenerator "-reports:$Reports" -targetdir:"./CoverageReport" -reporttypes:"Html;Badges"

$reportPath = Join-Path $PWD "CoverageReport" "index.html"
Write-Host "Coverage report: $reportPath"
