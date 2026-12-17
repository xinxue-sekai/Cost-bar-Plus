# Fetch the public CPU runtime or verify a local v1.0.0 resource folder.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDir,
    [string]$OcrSource,
    [switch]$Offline
)
$ErrorActionPreference = 'Stop'
$cache = Join-Path $PSScriptRoot '..\.cache\ocr'
$model = Join-Path $OutputDir 'model\ocr'
New-Item -ItemType Directory -Path $model -Force | Out-Null
$base = 'https://raw.githubusercontent.com/MaaXYZ/MaaCommonAssets/dabcd4681ac990dc4361de26416d986abd80e4aa'
$keys = 'B5F2BFE2BDD9448429E3E82B51C789775D9B42F2403D082B00662EB77E401C5D'
$weights = '7DCF6298D77D2A6EB44C1EBEED990826CA895A9C68D955A3EACE00763D052949'

function Assert-FileDigest([string]$File, [string]$Digest) {
    if ((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -ne $Digest) {
        throw "SHA-256 mismatch: $File. Check file version and source."
    }
}
function Get-PinnedFile([string]$Name, [string]$Url, [string]$Digest) {
    $file = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
        if ($Offline) { throw "Missing offline cache file: $file" }
        Write-Host "Downloading $Name"
        $partial = "$file.$([guid]::NewGuid().ToString('N')).part"
        $ProgressPreference = 'SilentlyContinue'
        try {
            Invoke-WebRequest -Uri $Url -OutFile $partial -UseBasicParsing -TimeoutSec 300
            Assert-FileDigest $partial $Digest
            Move-Item -LiteralPath $partial -Destination $file
        } finally {
            if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
        }
    }
    Assert-FileDigest $file $Digest
    return $file
}
if ($OcrSource) {
    $source = (Resolve-Path -LiteralPath $OcrSource).Path
    if (Test-Path -LiteralPath "$source\maa_resource" -PathType Container) { $source = "$source\maa_resource" }
    $manifest = [ordered]@{
        'model\ocr\keys.txt' = $keys
        'model\ocr\rec.onnx' = $weights
        'onnxruntime_maa.dll' = '654C5D82DCE491BEFDBEDB57E1457F5AF49F6FB3D967A8C74CB4ADA545ED09F2'
        'DirectML.dll' = '9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1'
    }
    foreach ($key in $manifest.Keys) { Assert-FileDigest "$source\$key" $manifest[$key] }
    foreach ($key in $manifest.Keys) { Copy-Item -LiteralPath "$source\$key" -Destination "$OutputDir\$key" -Force }
    Copy-Item -LiteralPath "$PSScriptRoot\..\native\LICENSE-onnxruntime.txt" -Destination $OutputDir -Force
    return
}
New-Item -ItemType Directory -Path $cache -Force | Out-Null
$keyFile = Get-PinnedFile 'keys.txt' "$base/OCR/ppocr_v6/small/keys.txt" $keys
$recFile = Get-PinnedFile 'rec.onnx' "$base/OCR/ppocr_v6/small/rec.onnx" $weights
$package = 'microsoft.ml.onnxruntime.1.22.1.nupkg'
$archive = Get-PinnedFile $package "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime/1.22.1/$package" '7B091E012DCFEF2F9CC965F2252041101B1840C748FFBC1C18BA047BD6508B1C'
Copy-Item -LiteralPath $keyFile,$recFile -Destination $model -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    # The C# / C++ interface expects this filename even with the stock CPU runtime.
    $files = @{
        'runtimes/win-x64/native/onnxruntime.dll' = 'onnxruntime_maa.dll'
        'runtimes/win-x64/native/onnxruntime_providers_shared.dll' = 'onnxruntime_providers_shared.dll'
        'LICENSE' = 'LICENSE-onnxruntime.txt'
        'ThirdPartyNotices.txt' = 'ThirdPartyNotices.txt'
    }
    foreach ($key in $files.Keys) {
        $entry = $zip.GetEntry($key)
        if (!$entry) { throw "Missing NuGet entry: $key" }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $OutputDir $files[$key]), $true)
    }
} finally { $zip.Dispose() }
