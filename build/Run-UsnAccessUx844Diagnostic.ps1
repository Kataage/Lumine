param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('baseline', 'candidate')]
    [string]$Variant,
    [Parameter(Mandatory = $true)]
    [string]$SourceDirectory,
    [Parameter(Mandatory = $true)]
    [string]$PatchDirectory,
    [Parameter(Mandatory = $true)]
    [string]$EvidenceDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$base = '7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc'
$marker = 'LUMINE_844_USN_ACCESS_UI_SMOKE_OK'
$expectedHashes = [ordered]@{
    'product.diff' = '9e6de23e22fc9d7f2a1dca303dc7bbe070198238b5c22a2f9306c4be93a687c6'
    'smoke.diff' = 'ea84d97a5c921be21fc3bbc2a830e8591a625f67a5ab731ee484475429ce481e'
    'marker.diff' = '14058bac6a2e0192f1554d85d680fd3b82479bfff5d2aee6ae2dda035129cd33'
}
$source = [IO.Path]::GetFullPath($SourceDirectory)
$patchRoot = [IO.Path]::GetFullPath($PatchDirectory)
$evidence = [IO.Path]::GetFullPath($EvidenceDirectory)
[void][IO.Directory]::CreateDirectory($evidence)
$statusPath = Join-Path $evidence 'status.json'
$visualPath = Join-Path $source 'artifacts/visual-regression'
$status = [ordered]@{
    schema = 1
    variant = $Variant
    source_revision = $base
    control_revision = $env:GITHUB_SHA
    patch_hashes = [ordered]@{}
    candidate_applied = $false
    marker_expected = [int]($Variant -eq 'candidate')
    marker_count = 0
    state = 'started'
    stage = 'source-integrity'
    phases = [ordered]@{}
    visual_manifest_present = $false
    visual_manifest_surface_count = $null
    visual_png_count = $null
    evidence_inventory_failed = $false
}

function Save-Status {
    $tmp = "$statusPath.tmp"
    [IO.File]::WriteAllText($tmp, ($status | ConvertTo-Json -Depth 8),
        [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($tmp, $statusPath, $true)
}

function Invoke-GitCheck([string[]]$GitArgs) {
    $result = & git -C $source @GitArgs
    if ($LASTEXITCODE -ne 0) { throw "git verification failed in stage $($status.stage): $LASTEXITCODE" }
    return $result
}

function Invoke-DotnetPhase([string]$Name, [string[]]$CommandArgs) {
    $status.stage = $Name
    $record = [ordered]@{ state = 'running'; exit_code = $null; elapsed_ms = $null }
    $status.phases[$Name] = $record
    Save-Status
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        & dotnet @CommandArgs 2>&1 | ForEach-Object {
            $line = [string]$_
            if ($Name -eq 'app_smoke' -and [string]::Equals($line, $marker, [StringComparison]::Ordinal)) {
                $status.marker_count = [int]$status.marker_count + 1
            }
            # Keep the ordinary synthetic smoke/build output in the Actions log.
            # Do not export raw logs, source images or catalogs as artifacts.
            Write-Host $line
        }
        $record.exit_code = $LASTEXITCODE
        if ($record.exit_code -ne 0) {
            $record.state = 'failed'
            throw "$Name failed with exit code $($record.exit_code)."
        }
        $record.state = 'passed'
    }
    finally {
        $record.elapsed_ms = $watch.ElapsedMilliseconds
        if ($record.state -eq 'running') { $record.state = 'interrupted' }
        Save-Status
    }
}

function Record-VisualManifest {
    $manifest = Join-Path $visualPath 'manifest.tsv'
    $status.visual_manifest_present = Test-Path -LiteralPath $manifest -PathType Leaf
    if ($status.visual_manifest_present) {
        $rows = @(Import-Csv -LiteralPath $manifest -Delimiter ([char]9))
        $status.visual_manifest_surface_count = @($rows.surface | Sort-Object -Unique).Count
    }
    if (Test-Path -LiteralPath $visualPath -PathType Container) {
        $status.visual_png_count = @(Get-ChildItem -LiteralPath $visualPath -File -Filter '*.png').Count
    }
}

Save-Status
$locationPushed = $false
try {
    if ((Invoke-GitCheck @('rev-parse', 'HEAD')) -cne $base) {
        throw 'Frozen source revision mismatch.'
    }
    if (@(Invoke-GitCheck @('status', '--porcelain', '--untracked-files=all')).Count -ne 0) {
        throw 'Frozen source checkout is not clean.'
    }
    if (Test-Path -LiteralPath $visualPath) {
        throw 'Visual evidence directory already exists.'
    }

    $patchFiles = @()
    foreach ($name in $expectedHashes.Keys) {
        $file = Join-Path $patchRoot $name
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $status.patch_hashes[$name] = $hash
        if ($hash -cne $expectedHashes[$name]) { throw "Patch hash mismatch: $name" }
        $patchFiles += $file
    }
    Save-Status

    if ($Variant -eq 'candidate') {
        $status.stage = 'apply-candidate'
        Save-Status
        Invoke-GitCheck @('apply', '--check', $patchFiles[0], $patchFiles[1])
        Invoke-GitCheck @('apply', $patchFiles[0], $patchFiles[1])
        Invoke-GitCheck @('apply', '--check', $patchFiles[2])
        Invoke-GitCheck @('apply', $patchFiles[2])
        $changed = @(Invoke-GitCheck @('diff', '--name-only', 'HEAD') | Sort-Object)
        $expected = @('src/Lumine.App/ProductNavigationViews.cs', 'tests/Lumine.App.Smoke/Program.cs')
        if (($changed -join '|') -cne ($expected -join '|') -or
            @(Invoke-GitCheck @('ls-files', '--others', '--exclude-standard')).Count -ne 0) {
            throw 'Candidate changed unexpected source paths.'
        }
        $status.candidate_applied = $true
        Save-Status
    }

    # The source HEAD remains the frozen commit; JSON separately records
    # all candidate patch hashes instead of calling it a published revision.
    $env:LUMINE_REVISION = $base
    $env:LUMINE_HARDWARE_ID = 'github-windows-latest'
    Push-Location -LiteralPath $source
    $locationPushed = $true

    # These commands and the visual-output switch match the full existing App
    # smoke in windows-core (v2-foundation.yml); no filtered or shortened test.
    Invoke-DotnetPhase 'restore' @('restore', 'Lumine.sln')
    Invoke-DotnetPhase 'build' @('build', 'Lumine.sln', '-c', 'Release', '--no-restore')
    Invoke-DotnetPhase 'app_smoke' @('run', '--project',
        'tests/Lumine.App.Smoke/Lumine.App.Smoke.csproj', '-c', 'Release',
        '--no-build', '--', '--visual-output=artifacts/visual-regression')

    $status.stage = 'verify-evidence'
    Save-Status
    if ($status.marker_count -ne $status.marker_expected) {
        throw 'Targeted UI success marker count mismatch.'
    }
    Record-VisualManifest
    # The smoke itself still verifies the exact 88-name evidence set, including
    # missing and unexpected captures. Independently retain the manifest count.
    if (-not $status.visual_manifest_present -or $status.visual_manifest_surface_count -ne 88) {
        throw 'Full visual evidence manifest was not produced.'
    }
    $status.state = 'passed'
    $status.stage = 'complete'
}
catch {
    $status.state = 'failed'
    throw
}
finally {
    if ($locationPushed) { Pop-Location }
    try { Record-VisualManifest } catch { $status.evidence_inventory_failed = $true }
    Save-Status
}
