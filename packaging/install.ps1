[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
. (Join-Path $root 'CommandRegistry.ps1')
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
$payload = Join-Path $root 'payload'
$addinPayloadRoot = Join-Path $payload 'revit-addin'
$serverSource = Join-Path $payload 'server'
$appData = [Environment]::GetFolderPath('ApplicationData')
$localData = [Environment]::GetFolderPath('LocalApplicationData')
$serverTarget = Join-Path $localData "RevitMCP\servers\$version"
$stateRoot = Join-Path $localData 'RevitMCP\installations'
$backupRoot = Join-Path $localData ('RevitMCP\backups\' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))

if (Test-Path -LiteralPath $serverTarget -PathType Container) {
    $existingStates = @(Get-ChildItem -LiteralPath $stateRoot -Filter "install-$version-revit*.json" -File -ErrorAction SilentlyContinue)
    if ($existingStates.Count -eq 0) {
        throw "RevitMCP $version is already present, but its installation state could not be found. Run uninstall.ps1 or repair the installation before running setup again."
    }
    $existingState = Get-Content -LiteralPath $existingStates[0].FullName -Raw | ConvertFrom-Json
    if (-not $existingState.revitVersion) {
        throw "RevitMCP $version is already present, but its Revit version could not be determined. Run uninstall.ps1 or repair the installation before running setup again."
    }
    Write-Output "RevitMCP $version is already installed for Revit $($existingState.revitVersion). Version selection was skipped."
    return
}

function Get-InstalledRevitYears {
    $years = @()
    foreach ($year in 2020..2027) {
        $programPath = Join-Path ${env:ProgramFiles} "Autodesk\Revit $year"
        $registryPaths = @(
            "HKLM:\SOFTWARE\Autodesk\Revit\Autodesk Revit $year",
            "HKLM:\SOFTWARE\WOW6432Node\Autodesk\Revit\Autodesk Revit $year"
        )
        if ((Test-Path -LiteralPath $programPath) -or ($registryPaths | Where-Object { Test-Path $_ })) {
            $years += [string]$year
        }
    }
    return $years
}

function Select-RevitYear([string[]]$PackagedYears) {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $installed = @(Get-InstalledRevitYears)
    $choices = @($PackagedYears | Where-Object { $installed -contains $_ })
    $notice = 'インストール済みのRevitを表示しています。'
    if ($choices.Count -eq 0) {
        $choices = @($PackagedYears)
        $notice = 'インストール済みRevitを検出できないため、パッケージに含まれる年版を表示しています。'
    }
    if ($choices.Count -eq 0) { throw 'このパッケージには対応するRevit年版が含まれていません。' }

    $form = New-Object System.Windows.Forms.Form
    $form.Text = 'Revit MCP セットアップ'
    $form.StartPosition = 'CenterScreen'
    $form.Size = New-Object System.Drawing.Size(480, 230)
    $form.MinimizeBox = $false
    $form.MaximizeBox = $false
    $label = New-Object System.Windows.Forms.Label
    $label.Text = "使用するRevitのバージョンを選択してください。`r`n$notice"
    $label.AutoSize = $true
    $label.Location = New-Object System.Drawing.Point(24, 22)
    $form.Controls.Add($label)
    $combo = New-Object System.Windows.Forms.ComboBox
    $combo.DropDownStyle = 'DropDownList'
    $combo.Location = New-Object System.Drawing.Point(24, 85)
    $combo.Size = New-Object System.Drawing.Size(410, 30)
    [void]$combo.Items.AddRange([object[]]$choices)
    $combo.SelectedIndex = 0
    $form.Controls.Add($combo)
    $ok = New-Object System.Windows.Forms.Button
    $ok.Text = 'このバージョンでインストール'
    $ok.DialogResult = [System.Windows.Forms.DialogResult]::OK
    $ok.Location = New-Object System.Drawing.Point(220, 135)
    $ok.Size = New-Object System.Drawing.Size(214, 32)
    $form.AcceptButton = $ok
    $form.Controls.Add($ok)
    if ($form.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { throw 'インストールをキャンセルしました。' }
    return [string]$combo.SelectedItem
}

$packagedYears = @(Get-ChildItem -LiteralPath $addinPayloadRoot -Directory -ErrorAction Stop | ForEach-Object Name | Where-Object { $_ -match '^20\d{2}$' } | Sort-Object)
$revitVersion = Select-RevitYear -PackagedYears $packagedYears
$addinSource = Join-Path $addinPayloadRoot $revitVersion
$addinTarget = Join-Path $appData "Autodesk\Revit\Addins\$revitVersion"
$statePath = Join-Path $stateRoot "install-$version-revit$revitVersion.json"

if (Get-Process -Name Revit -ErrorAction SilentlyContinue) { throw 'Close Revit before installing. Revit was not closed automatically.' }
if (-not (Get-Command node.exe -ErrorAction SilentlyContinue) -or -not (Get-Command npm.cmd -ErrorAction SilentlyContinue)) { throw 'Node.js 20 or newer and npm are required. Install Node.js, then run this installer again.' }
$nodeVersion = (& node.exe --version).Trim().TrimStart('v').Split('.')[0]
if ([int]$nodeVersion -lt 20) { throw "Node.js 20 or newer is required; found $(& node.exe --version)." }
foreach ($path in @((Join-Path $root 'CommandRegistry.ps1'), (Join-Path $addinSource 'mcp-servers-for-revit.addin'), (Join-Path $addinSource 'revit_mcp_plugin\RevitMCPPlugin.dll'), (Join-Path $serverSource 'build\index.js'), (Join-Path $serverSource 'package-lock.json'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Package is incomplete: $path" }
}

New-Item -ItemType Directory -Path $stateRoot, $addinTarget -Force | Out-Null
$serverTemp = "$serverTarget.installing-$([Guid]::NewGuid().ToString('N'))"
$installedFiles = [Collections.Generic.List[string]]::new()
$backups = [Collections.Generic.List[object]]::new()
$serverMoved = $false
try {
    if (Test-Path -LiteralPath $serverTarget) { throw "Version $version is already installed. Run uninstall.ps1 for that version before reinstalling." }
    New-Item -ItemType Directory -Path $serverTemp, $backupRoot | Out-Null
    Copy-Item -Path (Join-Path $serverSource '*') -Destination $serverTemp -Recurse -Force
    Push-Location $serverTemp
    try {
        & npm.cmd ci --omit=dev --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed with exit code $LASTEXITCODE; Revit files have not been changed." }
    } finally { Pop-Location }

    Move-Item -LiteralPath $serverTemp -Destination $serverTarget
    $serverMoved = $true

    $sourceFiles = Get-ChildItem -LiteralPath $addinSource -File -Recurse
    foreach ($sourceFile in $sourceFiles) {
        $relative = $sourceFile.FullName.Substring($addinSource.Length).TrimStart('\')
        $destination = Join-Path $addinTarget $relative
        $priorRegistry = $null
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        if (Test-Path -LiteralPath $destination -PathType Leaf) {
            $backupFile = Join-Path $backupRoot $relative
            New-Item -ItemType Directory -Path (Split-Path -Parent $backupFile) -Force | Out-Null
            Copy-Item -LiteralPath $destination -Destination $backupFile
            $backups.Add([pscustomobject]@{ path = $destination; backup = $backupFile })
            if ($relative -ieq 'revit_mcp_plugin\Commands\commandRegistry.json') { $priorRegistry = $backupFile }
        }
        $installedFiles.Add($destination)
        Copy-Item -LiteralPath $sourceFile.FullName -Destination $destination -Force

        if ($relative -ieq 'revit_mcp_plugin\Commands\commandRegistry.json') {
            $registry = Get-Content -LiteralPath $destination -Raw | ConvertFrom-Json
            $previous = if ($priorRegistry) { Get-Content -LiteralPath $priorRegistry -Raw | ConvertFrom-Json } else { $null }
            $registry = Merge-RevitMcpCommandRegistry -UpdatedRegistry $registry -ExistingRegistry $previous
            $registry | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath $destination -Encoding utf8
        }
    }

    $serverFiles = @(Get-ChildItem -LiteralPath $serverTarget -File -Recurse | ForEach-Object {
        [pscustomobject]@{ path = $_.FullName; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    })
    $addinFiles = @($installedFiles | ForEach-Object { [pscustomobject]@{ path = $_; sha256 = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash } })
    $state = [ordered]@{ product = 'RevitMCP'; version = $version; revitVersion = $revitVersion; addinFiles = $addinFiles; serverFiles = $serverFiles; backups = @($backups); backupRoot = $backupRoot; serverTarget = $serverTarget; installedAt = [DateTime]::UtcNow.ToString('o') }
    $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $statePath -Encoding utf8
    Write-Output "Installed RevitMCP $version for Revit $revitVersion. Revit has not been started. Configure your MCP client using the packaged README."
} catch {
    foreach ($item in $backups) { if (Test-Path -LiteralPath $item.backup) { Copy-Item -LiteralPath $item.backup -Destination $item.path -Force } }
    foreach ($path in $installedFiles) { if (-not ($backups.path -contains $path) -and (Test-Path -LiteralPath $path)) { Remove-Item -LiteralPath $path -Force } }
    if ($serverMoved -and (Test-Path -LiteralPath $serverTarget)) { Remove-Item -LiteralPath $serverTarget -Recurse -Force }
    if (Test-Path -LiteralPath $serverTemp) { Remove-Item -LiteralPath $serverTemp -Recurse -Force }
    throw
}
