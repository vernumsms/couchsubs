# SPDX-License-Identifier: AGPL-3.0-only
param(
    [Parameter(Mandatory=$true)][string]$Destination,
    [string]$Archive
)
$ErrorActionPreference = 'Stop'
$manifest = Get-Content (Join-Path $PSScriptRoot 'recorded-dubbing.json') -Raw | ConvertFrom-Json
$destinationPath = [IO.Path]::GetFullPath($Destination)
$packPath = Join-Path $destinationPath 'gta6-capiche'
if (Test-Path -LiteralPath $packPath) { throw "Dublaj hedefi zaten var: $packPath" }
if (-not $Archive) {
    $download = Join-Path ([IO.Path]::GetTempPath()) ('couchsubs-pack-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $download | Out-Null
    # gh supports authenticated draft assets during the release build and public assets thereafter.
    gh release download $manifest.release --repo $manifest.repository --pattern $manifest.asset --dir $download
    if ($LASTEXITCODE -ne 0) { throw 'Hazır dublaj indirilemedi' }
    $Archive = Join-Path $download $manifest.asset
}
$Archive = [IO.Path]::GetFullPath($Archive)
if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash.ToLowerInvariant() -ne $manifest.sha256) {
    throw 'Hazır dublaj arşivinin SHA256 özeti tutmadı'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($Archive)
try {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $zip.Entries) {
        if ($entry.FullName -notmatch '^gta6-capiche/(index\.json|audio/[a-zA-Z0-9_.-]+\.(mp3|wav))$' -or
            -not $seen.Add($entry.FullName)) { throw "Geçersiz arşiv girdisi: $($entry.FullName)" }
    }
    if ($zip.Entries.Count -ne $manifest.audioFiles + 1) { throw 'Arşivdeki dosya sayısı tutmadı' }
} finally { $zip.Dispose() }
New-Item -ItemType Directory -Path $destinationPath -Force | Out-Null
[IO.Compression.ZipFile]::ExtractToDirectory($Archive, $destinationPath)
if ((Get-FileHash -LiteralPath (Join-Path $packPath 'index.json') -Algorithm SHA256).Hash.ToLowerInvariant() -ne $manifest.indexSha256) {
    throw 'Hazır dublaj indeksinin SHA256 özeti tutmadı'
}
Write-Host "Hazır dublaj doğrulandı: $($manifest.audioFiles) ses, $($manifest.catalogRows) katalog satırı."
