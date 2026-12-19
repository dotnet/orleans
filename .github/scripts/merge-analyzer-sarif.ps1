[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $InputDirectory,

    [Parameter(Mandatory)]
    [string] $OutputFile,

    [Parameter(Mandatory)]
    [string] $AutomationIdPrefix
)

$sarifFiles = @(Get-ChildItem -Path $InputDirectory -Filter '*.sarif' -File | Sort-Object Name)
if ($sarifFiles.Count -eq 0)
{
    throw "No SARIF files were found in '$InputDirectory'."
}

$runs = foreach ($sarifFile in $sarifFiles)
{
    $document = Get-Content -Path $sarifFile.FullName -Raw | ConvertFrom-Json
    foreach ($run in $document.runs)
    {
        # When several descriptors share a rule id, the compiler writes an override for each of them but points
        # every one at the first descriptor's index, so identical entries appear in ruleConfigurationOverrides.
        # Code scanning rejects a SARIF file with duplicate items, and dropping an identical entry loses nothing.
        foreach ($invocation in @($run.invocations))
        {
            if ($null -ne $invocation.ruleConfigurationOverrides)
            {
                $seenOverrides = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
                $invocation.ruleConfigurationOverrides = @(
                    $invocation.ruleConfigurationOverrides |
                        Where-Object { $seenOverrides.Add(($_ | ConvertTo-Json -Depth 100 -Compress)) })
            }
        }

        $automationDetails = [pscustomobject] @{
            id = "$AutomationIdPrefix/$($sarifFile.BaseName)/"
        }
        $run | Add-Member -MemberType NoteProperty -Name automationDetails -Value $automationDetails -Force
        $run
    }
}

$mergedDocument = [ordered] @{
    version   = '2.1.0'
    '$schema' = 'https://json.schemastore.org/sarif-2.1.0.json'
    runs      = @($runs)
}

$outputDirectory = Split-Path -Path $OutputFile -Parent
New-Item -ItemType Directory -Force $outputDirectory | Out-Null
$mergedDocument | ConvertTo-Json -Depth 100 | Set-Content -Path $OutputFile -Encoding utf8NoBOM
