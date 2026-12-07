param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\..\output\chrome-web-store')
)

$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '..'
$store = Join-Path $source 'store'
$manifest = Get-Content -LiteralPath (Join-Path $store 'manifest.json') -Raw | ConvertFrom-Json
$name = "Captura-SGO-$($manifest.version)"
$output = New-Item -ItemType Directory -Path $OutputDirectory -Force
$stage = New-Item -ItemType Directory -Path (Join-Path $output.FullName $name) -Force
$files = @('manifest.json', 'background.js', 'content-sgo.js', 'destination.js', 'options.html', 'options.js', 'options.css')
foreach ($file in $files) {
    Copy-Item -LiteralPath (Join-Path $store $file) -Destination $stage.FullName -Force
}
Copy-Item -LiteralPath (Join-Path $source 'content-dxn.js') -Destination $stage.FullName -Force
$iconDirectory = New-Item -ItemType Directory -Path (Join-Path $stage.FullName 'icons') -Force
foreach ($icon in $manifest.icons.PSObject.Properties.Value) {
    Copy-Item -LiteralPath (Join-Path $store $icon) -Destination $iconDirectory.FullName -Force
}

$archive = Join-Path $output.FullName "$name.zip"
$archivePaths = @($files + 'content-dxn.js' | ForEach-Object { Join-Path $stage.FullName $_ })
$archivePaths += $iconDirectory.FullName
Compress-Archive -LiteralPath $archivePaths -DestinationPath $archive -Force
Write-Output $archive
