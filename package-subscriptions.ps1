$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = $PSScriptRoot
$publish = Join-Path $root 'publish\win-x64-subscriptions'
$extracted = Join-Path $root 'publish\verify-subscriptions-archive'
$archive = Join-Path (Split-Path $root) 'NodeManager-Portable-2.0.0-subscriptions-test.zip'
$tempZip = "$archive.partial"
if ((Test-Path $archive) -or (Test-Path $tempZip) -or (Test-Path $extracted)) { throw 'Packaging targets must be unused.' }

$required = @('NodeManager2.exe', 'core\sing-box.exe', 'core\LICENSE', 'core\libcronet.dll', 'Assets\AppIcon.ico')
foreach ($relative in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $publish $relative) -PathType Leaf)) { throw "Missing published file: $relative" }
}
foreach ($relative in @('README-FIRST.txt', 'BUILD-STATUS.md')) { Copy-Item -LiteralPath (Join-Path $root $relative) -Destination $publish }
$notices = New-Item -Path (Join-Path $publish 'third-party') -ItemType Directory -Force
foreach ($name in @('THIRD-PARTY-NOTICES.md', 'sing-box-v1.14.7-source.zip')) {
    Copy-Item -LiteralPath (Join-Path $root "third-party\$name") -Destination $notices.FullName
}
$source = @(Get-ChildItem -LiteralPath $publish -Recurse -File -Force)
if ($source | Where-Object { $_.Name -match '^(node-pool\.|runtime\.json$|node-manager\.log)' }) { throw 'User or runtime data present in staging.' }
[IO.Compression.ZipFile]::CreateFromDirectory($publish, $tempZip, [IO.Compression.CompressionLevel]::Optimal, $false)
[IO.Compression.ZipFile]::ExtractToDirectory($tempZip, $extracted)
$count = @(Get-ChildItem -LiteralPath $extracted -Recurse -File -Force).Count
if ($count -ne $source.Count) { throw "Expected $($source.Count) extracted files, got $count." }
foreach ($file in $source) {
    $relative = $file.FullName.Substring($publish.Length + 1)
    $copy = Join-Path $extracted $relative
    if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) { throw "Extracted hash mismatch: $relative" }
}
$version = & (Join-Path $extracted 'core\sing-box.exe') version
if ($LASTEXITCODE -ne 0 -or ($version -join ' ') -notmatch 'sing-box version 1\.14\.7\b') { throw 'Unexpected core version in extracted package.' }
Move-Item -LiteralPath $tempZip -Destination $archive
$result = Get-FileHash -LiteralPath $archive -Algorithm SHA256
"$($result.Hash)  $(Split-Path $archive -Leaf)" | Set-Content -LiteralPath "$archive.sha256.txt" -Encoding Ascii
Write-Output "Verified $count extracted files against the publish directory."
$version | Select-Object -First 1
Get-Item -LiteralPath $archive | Select-Object FullName,Length
$result | Select-Object Hash,Path
