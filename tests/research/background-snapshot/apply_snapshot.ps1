$ErrorActionPreference='Stop'
./tests/research/background-sidecar/apply_sidecar.ps1
$repo='src/Lumine.Library/LibraryRepository.SimilarityBackground.cs'
$smoke='tests/Lumine.Library.Smoke/SimilarityBackgroundPersistenceSmoke.cs'
if ((Get-FileHash -LiteralPath $repo -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'cff430b48672710e48c9f09d9df1bb21ef6679749e1bdd7c6adfb6c6cc7c199f') { throw 'Reference repository changed' }
if ((Get-FileHash -LiteralPath $smoke -Algorithm SHA256).Hash.ToLowerInvariant() -ne '91490a7f3a1ccfa91626c73e9dde9bb54a5f02b187b16ed0887368af81112234') { throw 'Reference smoke changed' }
$source='tests/research/background-snapshot/OptimizedRepository.cs'
$test='tests/research/background-snapshot/OptimizedSmoke.cs'
if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'c1fe2249890114f39b23fa75f96116e4bbe642eb0cc4ed40018de11b3e01cc8a') { throw 'Snapshot candidate changed' }
if ((Get-FileHash -LiteralPath $test -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'f06787c784ea227c39af260101623a6b97468f82b901a519d107d71574a81931') { throw 'Snapshot smoke changed' }
Copy-Item -LiteralPath $source -Destination $repo -Force
Copy-Item -LiteralPath $test -Destination $smoke -Force
