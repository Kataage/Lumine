param(
    [Parameter(Mandatory = $true)][string]$NativeAotDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [Parameter(Mandatory = $true)][string]$ExpectedRevision
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$exe = Join-Path (Resolve-Path -LiteralPath $NativeAotDirectory).Path 'Lumine.App.exe'
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force -Path $output | Out-Null
$root = Join-Path $env:RUNNER_TEMP ('lumine-generation-viewer-' + [Guid]::NewGuid().ToString('N'))
$library = Join-Path $root 'images'
New-Item -ItemType Directory -Force -Path $library | Out-Null
# Codec-valid, metadata-bearing synthetic fixture from the existing product smoke.
$png = [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=')
foreach ($i in 0..511) {
    [IO.File]::WriteAllBytes((Join-Path $library ('fixture-{0:D4}.png' -f $i)), $png)
}
$oldMode = $env:LUMINE_GENERATION_INGESTION_ACCEPTANCE
$oldPreview = $env:LUMINE_GENERATION_INGESTION_PREVIEW
$oldSetting = $env:LUMINE_GENERATION_INGESTION
try {
    $env:LUMINE_GENERATION_INGESTION_PREVIEW = $null
    $env:LUMINE_GENERATION_INGESTION = $null
    # Fresh data roots for each arm; same exact package and fixture library.
    # ABBA order limits simple monotonic warmup bias, not all host noise.
    $trial = 0
    # The fifth trial is a separate default-attachment proof, not an A/B sample.
    foreach ($mode in @('baseline','preview','preview','baseline','default')) {
        $trial++
        $env:LUMINE_GENERATION_INGESTION_ACCEPTANCE = $mode
        $trialRoot = Join-Path $root ("trial-$trial")
        $evidence = Join-Path $output ("trial-$trial-$mode")
        New-Item -ItemType Directory -Force -Path $evidence | Out-Null
        try {
            # The real acceptance contract is a ten-second idle settle. The
            # one-second small-wrapper shortcut failed even with ingestion off
            # on this larger corpus. Keep all queue/worker/failure gates strict.
            & (Join-Path $PSScriptRoot 'Run-RealLibraryAcceptance.ps1') -Exe $exe -Library $library -OutputDirectory $trialRoot -MinimumAssets 512 -BrowseSeconds 1 -IdleSeconds 10 -MaxFastScrollMs 30000 -Revision $ExpectedRevision
            $cold = Get-Content -LiteralPath (Join-Path $trialRoot 'cold.json') -Raw | ConvertFrom-Json
            $m = $cold.metadata
            if ($m.'generation.ab.mode' -ne $mode -or $m.'generation.ab.result' -ne 'pass' -or
                [int]$m.'generation.ab.scroll.n' -ne 14 -or [int]$m.'generation.ab.detail.n' -ne 4) {
                throw "Generation Viewer trial $trial did not produce actual matching workload evidence."
            }
            if ($mode -eq 'preview' -and ([int]$m.'generation.ab.stored' -ne 512 -or [int]$m.'generation.ab.paused_delta' -lt 1)) {
                throw "Generation Viewer trial $trial did not prove actual ingestion and foreground suppression."
            }
            if ($mode -eq 'baseline' -and [int]$m.'generation.ab.stored' -ne 0) { throw 'Baseline ingestion not disabled.' }
            if ($mode -eq 'default' -and [int]$m.'generation.ab.stored' -ne 512) { throw 'Default attachment did not ingest all fixtures.' }
            Write-Host "[metadata-825-viewer-ab] trial=$trial mode=$mode scroll_p50_ms=$($m.'generation.ab.scroll.p50_ms') scroll_p95_ms=$($m.'generation.ab.scroll.p95_ms') scroll_max_ms=$($m.'generation.ab.scroll.max_ms') detail_p50_ms=$($m.'generation.ab.detail.p50_ms') detail_max_ms=$($m.'generation.ab.detail.max_ms') stored=$($m.'generation.ab.stored') paused=$($m.'generation.ab.paused_delta') during_browse=$($m.'generation.ab.stored_during_browse')"
        }
        catch {
            # Print only synthetic trial diagnostics; retained files remain the
            # authoritative evidence. Never convert a failed trial into a pass.
            Write-Host "[metadata-825-viewer-ab] FAIL trial=$trial mode=$mode"
            $failedResult = Join-Path $trialRoot 'cold.json'
            if (Test-Path -LiteralPath $failedResult) {
                try {
                    $failed = Get-Content -LiteralPath $failedResult -Raw | ConvertFrom-Json
                    $failed.metadata.PSObject.Properties | Where-Object { $_.Name -like 'generation.ab.*' -or $_.Name -like 'acceptance.failure*' } | ForEach-Object {
                        Write-Host ("[metadata-825-viewer-ab] {0}={1}" -f $_.Name, $_.Value)
                    }
                }
                catch { Write-Host 'Failed to read partial synthetic trial diagnostics.' }
            }
            throw
        }
        finally {
            if (Test-Path -LiteralPath $trialRoot) {
                Get-ChildItem -LiteralPath $trialRoot -File | Where-Object { $_.Extension -in @('.json','.txt') } | Copy-Item -Destination $evidence
                $log = Join-Path $trialRoot 'data/logs/runtime.log'
                if (Test-Path -LiteralPath $log) { Copy-Item -LiteralPath $log -Destination $evidence }
            }
        }
    }
    # Source integrity: acceptance may mutate its separate functional fixture,
    # never these input files.
    $files = @(Get-ChildItem -LiteralPath $library -File)
    if ($files.Count -ne 512) { throw 'Source file count changed.' }
    $expected = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($png))
    foreach ($file in $files) {
        if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $expected) {
            throw 'Source fixture changed.'
        }
    }
    Write-Host '[metadata-825-viewer-ab] PASS four same-runner comparison trials and default attachment; all sources unchanged.'
}
finally {
    $env:LUMINE_GENERATION_INGESTION_ACCEPTANCE = $oldMode
    $env:LUMINE_GENERATION_INGESTION_PREVIEW = $oldPreview
    $env:LUMINE_GENERATION_INGESTION = $oldSetting
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
