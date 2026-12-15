#requires -Version 7.2
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Output = 'artifacts/baseline'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root $Output
New-Item -ItemType Directory -Force $out | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$log = Join-Path $out "hotpath-$stamp.log"
$metadata = Join-Path $out "hotpath-$stamp.json"
$allocation = Join-Path $out "hotpath-$stamp.allocations.json"

$dotnetVersion = (& dotnet --version | Out-String).Trim()
$commit = (& git -C $root rev-parse HEAD | Out-String).Trim()
$started = [Diagnostics.Stopwatch]::StartNew()
$testArgs = @(
    'test',
    (Join-Path (Join-Path (Join-Path $root 'tests') 'NginxSharp.Tests') 'NginxSharp.Tests.csproj'),
    '--configuration', $Configuration,
    '--nologo',
    '--',
    '--filter', 'FullyQualifiedName~ComplexValueHotPathReportsSingleResultAllocation',
    '--output', 'normal'
)

$env:NGINXSHARP_BASELINE_OUTPUT = $allocation
try {
    & dotnet @testArgs 2>&1 | Tee-Object -FilePath $log
    if ($LASTEXITCODE -ne 0) {
        throw "Hot-path baseline test failed; see $log"
    }
}
finally {
    Remove-Item Env:NGINXSHARP_BASELINE_OUTPUT -ErrorAction SilentlyContinue
}

if (!(Test-Path $allocation)) {
    throw "Hot-path baseline did not produce allocation metrics: $allocation"
}

[pscustomobject]@{
    timestamp = (Get-Date).ToUniversalTime().ToString('o')
    commit = $commit
    configuration = $Configuration
    dotnet = $dotnetVersion
    os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
    framework = [System.Runtime.InteropServices.RuntimeInformation]::FrameworkDescription
    architecture = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
    elapsedSeconds = [math]::Round($started.Elapsed.TotalSeconds, 3)
    allocation = Get-Content $allocation -Raw | ConvertFrom-Json
    testLog = [IO.Path]::GetRelativePath($root, $log)
} | ConvertTo-Json -Depth 4 | Set-Content -Path $metadata -Encoding utf8

Write-Host "Baseline metadata: $metadata"
Write-Host "Baseline test log: $log"
