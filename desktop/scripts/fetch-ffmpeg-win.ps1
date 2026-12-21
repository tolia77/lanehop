# scripts/fetch-ffmpeg-win.ps1
# Downloads BtbN FFmpeg 8.1 LGPL shared win64 and extracts DLLs to ReControl.Desktop\ffmpeg\
# Run from any directory; all paths are resolved relative to this script's location.
#
# Usage: powershell -ExecutionPolicy Bypass -File scripts\fetch-ffmpeg-win.ps1

$ErrorActionPreference = 'Stop'

# Pinned to a month-end build: those are kept, while daily builds and old branches in "latest" disappear.
# The major version must match SIPSorceryMedia.FFmpeg (8.1 -> avcodec-62.dll). Update the URL and checksum together.
$url    = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-11-30-12-45/ffmpeg-n8.1.3-1018-g945159fc5b-win64-lgpl-shared-8.1.zip"
$sha256 = "ee25bbe9f737686b2184ff119cada3f3db3371e73d9a5839c63feaee84537d4e"
# Assert LGPL build: filename must contain "lgpl-shared" (Pitfall 7 guard)
if ($url -notmatch "lgpl-shared") { throw "URL does not contain lgpl-shared -- aborting to prevent GPL build" }

$archive  = Join-Path $env:TEMP "ffmpeg-win64.zip"
$expanded = Join-Path $env:TEMP "ffmpeg-win64-expanded"
$destDir  = Join-Path $PSScriptRoot "..\ReControl.Desktop\ffmpeg"
$destDir  = [System.IO.Path]::GetFullPath($destDir)

Write-Host "Downloading FFmpeg 8.1 LGPL shared (win64)..."
Write-Host "  URL: $url"
# Retry-with-backoff rides out transient GitHub/CDN 5xx (e.g. 504 Gateway Time-out).
# Windows PowerShell 5.1 Invoke-WebRequest has no -MaximumRetryCount, so retry manually.
$maxAttempts = 5
for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
    try {
        Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing
        break
    } catch {
        if ($attempt -eq $maxAttempts) { throw "Download failed after $maxAttempts attempts: $($_.Exception.Message)" }
        $delay = 3 * $attempt
        Write-Host "  Attempt $attempt failed ($($_.Exception.Message)); retrying in $delay s..."
        Start-Sleep -Seconds $delay
    }
}

# Sanity-check the archive before extracting: guards against a saved HTML error page.
if (-not (Test-Path $archive) -or (Get-Item $archive).Length -lt 102400) {
    throw "Downloaded file is not a valid archive (got $((Get-Item $archive -ErrorAction SilentlyContinue).Length) bytes) -- aborting"
}

if ((Get-FileHash $archive -Algorithm SHA256).Hash -ne $sha256) {
    Remove-Item $archive -Force
    throw "Checksum mismatch for $url -- aborting"
}

Write-Host "Extracting DLLs..."
if (Test-Path $expanded) { Remove-Item $expanded -Recurse -Force }
Expand-Archive -Path $archive -DestinationPath $expanded -Force

# DLLs are in <archive-root>/bin/*.dll
$binDir = Get-ChildItem $expanded -Recurse -Filter "bin" -Directory | Select-Object -First 1
if (-not $binDir) { throw "Could not locate bin/ directory inside the FFmpeg archive at $expanded" }
Write-Host "  Found bin/ at: $($binDir.FullName)"

New-Item -ItemType Directory -Force -Path $destDir | Out-Null
# Drop DLLs from an earlier FFmpeg major version so they are not packaged too.
Remove-Item (Join-Path $destDir "*.dll") -Force -ErrorAction SilentlyContinue
Copy-Item "$($binDir.FullName)\*.dll" $destDir -Force

Write-Host "FFmpeg DLLs copied to $destDir"
Write-Host "  Files: $(Get-ChildItem $destDir -Filter '*.dll' | Select-Object -ExpandProperty Name | Sort-Object)"

Remove-Item $archive, $expanded -Recurse -Force
Write-Host "Cleanup complete."
