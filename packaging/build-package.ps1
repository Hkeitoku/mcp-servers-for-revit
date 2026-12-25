[CmdletBinding()]
param(
    [string]$Version,
    [string]$OutputDirectory = (Join-Path $env:USERPROFILE 'Downloads\ACC納品準備'),
    [string]$DynamoPackagePath,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$serverRoot = Join-Path $repoRoot 'server'
$revitYears = 2020..2026
$stagingRoot = Join-Path ([IO.Path]::GetTempPath()) ('RevitMCP-package-' + [Guid]::NewGuid().ToString('N'))

function Assert-PathUnder([string]$Path, [string]$Parent) {
    $fullPath = [IO.Path]::GetFullPath($Path).TrimEnd('\') + '\'
    $fullParent = [IO.Path]::GetFullPath($Parent).TrimEnd('\') + '\'
    if (-not $fullPath.StartsWith($fullParent, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing path outside the expected directory: $fullPath"
    }
}

try {
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $packageJson = Get-Content (Join-Path $serverRoot 'package.json') -Raw | ConvertFrom-Json
        $Version = [string]$packageJson.version
    }
    if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
        throw "Version must be a semantic version (for example 1.2.3): $Version"
    }

    if (-not $SkipBuild) {
        foreach ($year in $revitYears) {
            $shortYear = $year.ToString().Substring(2)
            $configuration = "Release R$shortYear"
            & dotnet build (Join-Path $repoRoot 'mcp-servers-for-revit.sln') -c $configuration -v m
            if ($LASTEXITCODE -ne 0) { throw "Revit $year solution build failed with exit code $LASTEXITCODE" }
        }
        Push-Location $serverRoot
        try {
            & npm test
            if ($LASTEXITCODE -ne 0) { throw "MCP server tests failed with exit code $LASTEXITCODE" }
        }
        finally { Pop-Location }
    }

    $addinSources = @{}
    foreach ($year in $revitYears) {
        $shortYear = $year.ToString().Substring(2)
        $source = Join-Path $repoRoot "plugin\bin\AddIn $year Release R$shortYear"
        $addinSources[$year.ToString()] = $source
    }
    $required = @(
        (Join-Path $serverRoot 'build\index.js'),
        (Join-Path $serverRoot 'package.json'),
        (Join-Path $serverRoot 'package-lock.json'),
        (Join-Path $PSScriptRoot 'install.ps1'),
        (Join-Path $PSScriptRoot 'CommandRegistry.ps1'),
        (Join-Path $PSScriptRoot 'uninstall.ps1'),
        (Join-Path $PSScriptRoot 'README.md'),
        (Join-Path $PSScriptRoot 'install.bat')
    )
    foreach ($year in $revitYears) {
        $source = $addinSources[$year.ToString()]
        $required += @(
            (Join-Path $source 'mcp-servers-for-revit.addin'),
            (Join-Path $source 'revit_mcp_plugin\RevitMCPPlugin.dll'),
            (Join-Path $source 'revit_mcp_plugin\Commands\RevitMCPCommandSet\command.json'),
            (Join-Path $source "revit_mcp_plugin\Commands\RevitMCPCommandSet\$year\RevitMCPCommandSet.dll")
        )
    }
    $missing = @($required | Where-Object { -not (Test-Path -LiteralPath $_ -PathType Leaf) })
    if ($missing.Count -gt 0) { throw "Required package inputs are missing:`n$($missing -join "`n")" }

    & (Join-Path $PSScriptRoot 'tests\Test-CommandRegistryMerge.ps1')

    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $resolvedOutput = (Resolve-Path -LiteralPath $OutputDirectory).Path
    New-Item -ItemType Directory -Path $stagingRoot | Out-Null
    $packageRoot = Join-Path $stagingRoot 'RevitMCP-Setup'
    $payloadRoot = Join-Path $packageRoot 'payload'
    $addinTarget = Join-Path $payloadRoot 'revit-addin'
    $serverTarget = Join-Path $payloadRoot 'server'
    New-Item -ItemType Directory -Path $addinTarget, $serverTarget | Out-Null

    foreach ($year in $revitYears) {
        $yearTarget = Join-Path $addinTarget $year
        New-Item -ItemType Directory -Path $yearTarget -Force | Out-Null
        Copy-Item -Path (Join-Path $addinSources[$year.ToString()] '*') -Destination $yearTarget -Recurse -Force
        $commandRegistryTarget = Join-Path $yearTarget 'revit_mcp_plugin\Commands\commandRegistry.json'
        New-Item -ItemType Directory -Path (Split-Path -Parent $commandRegistryTarget) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repoRoot 'plugin\commandRegistry.reference.json') -Destination $commandRegistryTarget -Force
    }
    $serverBuildTarget = Join-Path $serverTarget 'build'
    New-Item -ItemType Directory -Path $serverBuildTarget | Out-Null
    Copy-Item -Path (Join-Path $serverRoot 'build\*') -Destination $serverBuildTarget -Recurse -Force
    Copy-Item (Join-Path $serverRoot 'package.json') (Join-Path $serverTarget 'package.json')
    Copy-Item (Join-Path $serverRoot 'package-lock.json') (Join-Path $serverTarget 'package-lock.json')
    Get-ChildItem -LiteralPath $packageRoot -Filter '*.pdb' -File -Recurse | Remove-Item -Force

    $dynamoIncluded = $false
    if (-not [string]::IsNullOrWhiteSpace($DynamoPackagePath)) {
        $resolvedDynamo = (Resolve-Path -LiteralPath $DynamoPackagePath).Path
        foreach ($relative in @('pkg.json', 'extra\DynamoMcpExtension_ExtensionDefinition.xml', 'bin\DynamoMcpExtension.dll')) {
            if (-not (Test-Path -LiteralPath (Join-Path $resolvedDynamo $relative) -PathType Leaf)) {
                throw "The optional Dynamo package is incomplete; missing $relative"
            }
        }
        Copy-Item $resolvedDynamo (Join-Path $payloadRoot 'dynamo-package') -Recurse
        $dynamoIncluded = $true
    }

    $metadata = [ordered]@{
        product = 'RevitMCP'
        version = $Version
        revitVersions = @($revitYears)
        generatedAtUtc = [DateTime]::UtcNow.ToString('o')
        dynamoPackageIncluded = $dynamoIncluded
        sourceCommit = (& git -C $repoRoot rev-parse --short HEAD 2>$null)
    }
    $metadata | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $packageRoot 'package-manifest.json') -Encoding utf8
    Copy-Item (Join-Path $PSScriptRoot 'install.ps1') $packageRoot
    Copy-Item (Join-Path $PSScriptRoot 'CommandRegistry.ps1') $packageRoot
    Copy-Item (Join-Path $PSScriptRoot 'uninstall.ps1') $packageRoot
    Copy-Item (Join-Path $PSScriptRoot 'install.bat') $packageRoot
    Copy-Item (Join-Path $PSScriptRoot 'README.md') $packageRoot
    $versionFile = Join-Path $packageRoot 'VERSION'
    Set-Content -LiteralPath $versionFile -Value $Version -Encoding ascii

    $date = Get-Date -Format 'yyyyMMdd'
    $baseName = "RevitMCP_Setup_v${Version}_${date}"
    $archivePath = Join-Path $resolvedOutput ($baseName + '.zip')
    for ($suffix = 2; (Test-Path -LiteralPath $archivePath); $suffix++) {
        $archivePath = Join-Path $resolvedOutput ("${baseName}_${suffix}.zip")
    }

    Compress-Archive -LiteralPath $packageRoot -DestinationPath $archivePath -CompressionLevel Optimal
    if (-not (Test-Path -LiteralPath $archivePath -PathType Leaf) -or (Get-Item -LiteralPath $archivePath).Length -le 0) {
        throw 'The package archive was not created or is empty.'
    }
    $zipStream = [IO.File]::OpenRead($archivePath)
    try {
        $signature = [byte[]]::new(4)
        $read = $zipStream.Read($signature, 0, 4)
        if ($read -ne 4 -or $signature[0] -ne 0x50 -or $signature[1] -ne 0x4B) { throw 'The output does not have a valid ZIP signature.' }
    } finally { $zipStream.Dispose() }
    $zipCheck = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        if ($zipCheck.Entries.Count -lt 5) { throw 'The ZIP archive is missing expected package files.' }
        $entryNames = @($zipCheck.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
        foreach ($expectedEntry in @('RevitMCP-Setup/install.ps1', 'RevitMCP-Setup/CommandRegistry.ps1', 'RevitMCP-Setup/uninstall.ps1', 'RevitMCP-Setup/install.bat', 'RevitMCP-Setup/payload/revit-addin/2026/mcp-servers-for-revit.addin', 'RevitMCP-Setup/payload/server/build/index.js')) {
            if (-not ($entryNames -contains $expectedEntry)) { throw "The ZIP archive is missing $expectedEntry" }
        }
    } finally { $zipCheck.Dispose() }

    Write-Output ([PSCustomObject]@{
        ArchivePath = $archivePath
        Bytes = (Get-Item -LiteralPath $archivePath).Length
        Version = $Version
        RevitVersions = ($revitYears -join ', ')
        DynamoPackageIncluded = $dynamoIncluded
    })
}
finally {
    if (Test-Path -LiteralPath $stagingRoot) {
        Assert-PathUnder -Path $stagingRoot -Parent ([IO.Path]::GetTempPath())
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force
    }
}
