param(
    [string]$TargetDir = (Join-Path $PSScriptRoot '..\assets\models')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'PaddleModelDictionary.ps1')

function Test-ModelFile([string]$Path, [string]$Hash) {
    return (Test-Path -LiteralPath $Path -PathType Leaf) -and
        ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Hash)
}

function Receive-ModelFile([uri]$Url, [string]$Path) {
    if ($Url.Scheme -ne 'https') { throw "Invalid model URL: $Url" }
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            Invoke-WebRequest -Uri $Url -OutFile $Path -UseBasicParsing -TimeoutSec 300
            return
        } catch {
            if ($attempt -eq 3) { throw }
            Start-Sleep -Seconds 2
        }
    }
}

function Write-ModelDictionary([string]$ArchivePath, [string]$OutputPath) {
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $entry = $archive.Entries | Where-Object { $_.Name -in @('inference.yml', 'inference.yaml') } | Select-Object -First 1
        if (-not $entry) { throw 'Dictionary archive does not contain inference.yml' }
        $reader = [IO.StreamReader]::new($entry.Open(), [Text.Encoding]::UTF8)
        try {
            Write-PaddleCharacterDictionary -Lines ($reader.ReadToEnd() -split '\r?\n') -Path $OutputPath | Out-Null
        } finally {
            $reader.Dispose()
        }
    } finally {
        $archive.Dispose()
    }
}

$manifestPath = Join-Path $PSScriptRoot '..\assets\models\version.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1) { throw 'Unsupported OCR model manifest' }
$assets = @(
    @{ Spec = $manifest.det; File = 'det.onnx' }
    @{ Spec = $manifest.rec; File = 'rec.onnx' }
    @{ Spec = $manifest.keys; File = 'ppocr_keys.txt' }
)
foreach ($asset in $assets) {
    if ("$($asset.Spec.name).$($asset.Spec.format)" -ne $asset.File -or $asset.Spec.sha256 -notmatch '^[0-9a-fA-F]{64}$') {
        throw "Invalid manifest entry for $($asset.File)"
    }
}

$fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TargetDir)
if ($fullPath -eq [IO.Path]::GetPathRoot($fullPath)) { throw 'Model destination must be a subdirectory' }
$targetPath = $fullPath.TrimEnd([char[]]@('\', '/'))
if ((Test-Path -LiteralPath $targetPath) -and -not (Test-Path -LiteralPath $targetPath -PathType Container)) {
    throw 'Model destination must be a directory'
}
$manifestTarget = Join-Path $targetPath 'version.json'
$needDownload = $assets | Where-Object { -not (Test-ModelFile (Join-Path $targetPath $_.File) $_.Spec.sha256) }
if (-not $needDownload) {
    if ([IO.Path]::GetFullPath($manifestPath) -ne $manifestTarget) {
        Copy-Item -LiteralPath $manifestPath -Destination $manifestTarget -Force
    }
    Write-Host "OCR models verified at $targetPath"
    return
}

$knownFiles = @('det.onnx', 'rec.onnx', 'ppocr_keys.txt', 'cls.onnx', 'version.json')
if (Test-Path -LiteralPath $targetPath -PathType Container) {
    $existing = Get-Item -LiteralPath $targetPath -Force
    $unexpected = Get-ChildItem -LiteralPath $targetPath -Force |
        Where-Object { $_.PSIsContainer -or $_.Name -notin $knownFiles } |
        Select-Object -First 1
    if (($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $unexpected) {
        throw 'Use a dedicated model directory without unrelated files to replace model assets.'
    }
}

$id = [Guid]::NewGuid().ToString('N')
$stagingPath = "$targetPath.download-$id"
$backupPath = "$targetPath.previous-$id"
[IO.Directory]::CreateDirectory($stagingPath) | Out-Null
try {
    foreach ($asset in $assets) {
        $installed = Join-Path $targetPath $asset.File
        $staged = Join-Path $stagingPath $asset.File
        if (Test-ModelFile $installed $asset.Spec.sha256) {
            Copy-Item -LiteralPath $installed -Destination $staged
        } else {
            Write-Host "Downloading $($asset.File)"
            $url = [uri]$asset.Spec.url
            if ($asset.File -eq 'ppocr_keys.txt' -and $url.AbsolutePath.EndsWith('.zip', [StringComparison]::OrdinalIgnoreCase)) {
                $archive = Join-Path $stagingPath 'dictionary.zip'
                Receive-ModelFile $url $archive
                Write-ModelDictionary $archive $staged
                Remove-Item -LiteralPath $archive
            } else {
                Receive-ModelFile $url $staged
            }
        }

        if (-not (Test-ModelFile $staged $asset.Spec.sha256)) { throw "SHA-256 mismatch for $($asset.File)" }
    }

    $classifier = Join-Path $targetPath 'cls.onnx'
    if ((Test-Path -LiteralPath $classifier -PathType Leaf) -and
        (-not $manifest.cls.sha256 -or (Test-ModelFile $classifier $manifest.cls.sha256))) {
        Copy-Item -LiteralPath $classifier -Destination $stagingPath
    }

    Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $stagingPath 'version.json')
    if (Test-Path -LiteralPath $targetPath -PathType Container) {
        [IO.Directory]::Move($targetPath, $backupPath)
    }
    try {
        [IO.Directory]::Move($stagingPath, $targetPath)
    } catch {
        if (Test-Path -LiteralPath $backupPath -PathType Container) {
            [IO.Directory]::Move($backupPath, $targetPath)
        }
        throw
    }
    if (Test-Path -LiteralPath $backupPath -PathType Container) {
        $otherFiles = Get-ChildItem -LiteralPath $backupPath -Force | Where-Object { $_.PSIsContainer -or $_.Name -notin $knownFiles }
        $reparsePoint = (Get-Item -LiteralPath $backupPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint
        if (-not $otherFiles -and -not $reparsePoint) {
            Remove-Item -LiteralPath $backupPath -Recurse -Force
        }
    }
    Write-Host "OCR models verified at $targetPath"
} finally {
    if (Test-Path -LiteralPath $stagingPath -PathType Container) {
        Remove-Item -LiteralPath $stagingPath -Recurse -Force
    }
}
