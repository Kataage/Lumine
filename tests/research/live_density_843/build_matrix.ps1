$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
$files = Join-Path $root "harness/tests/research/live_density_843"
$expected = [ordered]@{
  baseline = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc"
  candidate = "fd62553c7903e372d23b0e96e7b12047b9ce6384"
}
foreach ($arm in $expected.Keys) {
  Push-Location (Join-Path $root $arm)
  try {
    $actual = (git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $actual -ne $expected[$arm]) {
      throw "Unexpected $arm source revision: $actual"
    }
    if (git status --porcelain) {
      throw "$arm checkout must be clean before diagnostic overlay."
    }
    $dest = "tools/Lumine.Viewer.Benchmarks"
    # Only the headless diagnostic entry point is overlaid; Viewer assemblies
    # and all committed Windows acceptance gates use the pinned arm's code.
    Get-ChildItem -LiteralPath (Join-Path $files "overlay") -File | ForEach-Object {
      Copy-Item -LiteralPath $_.FullName -Destination $dest
    }
    dotnet build "$dest/Lumine.Viewer.Benchmarks.csproj" -c Release -v minimal
    if ($LASTEXITCODE -ne 0) {
      throw "Cannot build $arm diagnostic."
    }
  } finally {
    Pop-Location
  }
}
$exe = "baseline/tools/Lumine.Viewer.Benchmarks/bin/Release/net10.0/Lumine.Viewer.Benchmarks.dll"
dotnet $exe --live-density-root "$env:RUNNER_TEMP/lumine-density-fixture" --live-density-prepare-only 1
if ($LASTEXITCODE -ne 0) {
  throw "Cannot stage deterministic heavy sources."
}
