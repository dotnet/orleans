[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$target = Join-Path $PSScriptRoot 'test-codegenerator-graph.ps1'
$cases = @(
    @{ Name = 'clean'; Prefix = @(); Compact = $false }
    @{ Name = 'compact'; Prefix = @(); Compact = $true }
    @{ Name = 'warning'; Prefix = @('Warning: SDK diagnostic before discovery'); Compact = $false }
    @{ Name = 'banner and braces'; Prefix = @('Welcome to .NET!', 'Warning: value {not JSON}', ''); Compact = $true }
    @{ Name = 'malformed'; Prefix = @('Warning: diagnostic'); Malformed = $true; Error = 'Failed to parse test discovery' }
    @{ Name = 'missing'; Missing = $true; Error = 'Failed to parse test discovery' }
    @{ Name = 'trailing output'; Suffix = 'Unexpected trailing diagnostic'; Error = 'Failed to parse test discovery' }
    @{ Name = 'exit failure'; ExitCode = 7; Error = 'exit code 7' }
    @{ Name = 'unsupported version'; Version = '2.0'; Error = 'Unexpected test inventory version' }
    @{ Name = 'empty inventory'; Empty = $true; Error = 'empty CodeGen inventory' }
    @{ Name = 'different IDs'; Different = 'uid'; Error = 'inventories differ' }
    @{ Name = 'different traits'; Different = 'traits'; Error = 'inventories differ' }
    @{ Name = 'different assemblies'; Different = 'assemblyPath'; Error = 'inventories differ' }
    @{ Name = 'different names'; Different = 'displayName'; Error = 'inventories differ' }
    @{ Name = 'different architectures'; Different = 'architecture'; Error = 'inventories differ' }
    @{ Name = 'different frameworks'; Different = 'targetFramework'; Error = 'inventories differ' }
)
$state = @{}

function Invoke-DiscoveryStub {
    $state.Calls++
    if ($state.Case.ContainsKey('ExitCode')) {
        $global:LASTEXITCODE = $state.Case.ExitCode
        'Discovery failed intentionally.'
        return
    }
    $frameworkIndex = [Array]::IndexOf($args, '--framework')
    $framework = $args[$frameworkIndex + 1]
    $test = [ordered] @{ uid = 'test-1'; displayName = 'Test with {braces} and "quotes"'; traits = @(@{ name = 'Area'; value = 'CodeGen' }) }
    $container = [ordered] @{ assemblyPath = 'Tests.dll'; targetFramework = $framework; architecture = 'x64'; tests = @($test) }
    $case = $state.Case
    if ($state.Calls -eq 2 -and $case.ContainsKey('Different')) {
        switch ($case.Different) {
            'uid' { $test.uid = 'different' }
            'traits' { $test.traits = @(@{ name = 'Area'; value = 'Other' }) }
            'assemblyPath' { $container.assemblyPath = 'Other.dll' }
            'displayName' { $test.displayName = 'Other test' }
            'architecture' { $container.architecture = 'arm64' }
            'targetFramework' { $container.targetFramework = 'net9.0' }
        }
    }
    $version = if ($case.ContainsKey('Version')) { $case.Version } else { '1.0' }
    $containers = if ($case.ContainsKey('Empty')) { @() } else { @($container) }
    $document = [ordered] @{ version = $version; testContainers = @($containers) }
    $json = ConvertTo-Json $document -Depth 20 -Compress:($case.ContainsKey('Compact') -and $case.Compact)
    if ($case.ContainsKey('Malformed')) { $json = '{"version":' }
    if ($case.ContainsKey('Missing')) { $json = 'Warning: no discovery document was produced' }
    if ($case.ContainsKey('Prefix')) { $case.Prefix }
    $json -split '\r?\n'
    if ($case.ContainsKey('Suffix')) { $case.Suffix }
    $global:LASTEXITCODE = if ($case.ContainsKey('ExitCode')) { $case.ExitCode } else { 0 }
}

$exitCodeVariable = Get-Variable LASTEXITCODE -Scope Global -ErrorAction SilentlyContinue
$savedExitCode = if ($null -ne $exitCodeVariable) { $exitCodeVariable.Value } else { $null }
$passed = 0
try {
    foreach ($framework in 'net10.0', 'net11.0') {
        foreach ($case in $cases) {
            $state.Case = $case
            $state.Calls = 0
            $failure = $null
            $output = @()
            try {
                $output = @(& $target -Framework $framework -DotnetCommand Invoke-DiscoveryStub 6>&1)
            } catch {
                $failure = $_
            }
            if ($case.ContainsKey('Error')) {
                if ($null -eq $failure -or $failure.Exception.Message -notmatch $case.Error) {
                    throw "Case '$($case.Name)' ($framework) expected '$($case.Error)', actual '$failure'."
                }
                if ($case.Error -eq 'Failed to parse test discovery' -and
                    ($failure.Exception.Message -notmatch 'Raw discovery output:' -or
                     $failure.Exception.Message -notmatch [regex]::Escape($framework) -or
                     $failure.Exception.Message -notmatch 'Orleans.slnx')) {
                    throw "Case '$($case.Name)' lost the discovery output or solution/framework context."
                }
            } else {
                if ($null -ne $failure) { throw $failure }
                if ($state.Calls -ne 2 -or ($output -join '\n') -notmatch 'PASS CodeGen graph preserves 1 test IDs') {
                    throw "Case '$($case.Name)' ($framework) did not compare both inventories successfully."
                }
            }
            $passed++
        }
    }
} finally {
    if ($null -ne $exitCodeVariable) {
        $global:LASTEXITCODE = $savedExitCode
    } else {
        Remove-Variable LASTEXITCODE -Scope Global -ErrorAction SilentlyContinue
    }
}
Write-Output "PASS $passed CodeGen discovery output regression cases."
