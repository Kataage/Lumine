$ErrorActionPreference='Stop'
./tests/research/background-sidecar/apply_sidecar.ps1
$extractor='src/Lumine.Image/Similarity/SimilarityImageExtractor.cs'
if ((Get-FileHash -LiteralPath $extractor -Algorithm SHA256).Hash.ToLowerInvariant() -ne '069bedcc91183a1bf03bc4e01d1d45d83b065d18aabfc0a6748903057270829d') { throw 'Original extractor changed' }
git apply --check tests/research/onepass-background.patch
if ($LASTEXITCODE -ne 0) { throw 'One-pass patch check failed' }
git apply tests/research/onepass-background.patch
if ($LASTEXITCODE -ne 0) { throw 'One-pass patch failed' }
if ((Get-FileHash -LiteralPath $extractor -Algorithm SHA256).Hash.ToLowerInvariant() -ne '09ccc73240b6f1e7ea27672be92efd4a6af8b245ee9aa4db97b99f05928f3ee2') { throw 'One-pass extractor changed' }
$patch='tests/research/background-integration.patch'
if ((Get-FileHash -LiteralPath $patch -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'f76077d67658993fa8183095576ff485f6987f118568849f38c990c637b13291') { throw 'Integration patch mismatch' }
git apply --check $patch
if ($LASTEXITCODE -ne 0) { throw 'Integration patch check failed' }
git apply $patch
if ($LASTEXITCODE -ne 0) { throw 'Integration patch failed' }
$expected = @{
 'src/Lumine.Library/LibraryRepository.SimilarityBackground.cs'='25743010991ac8237676338d343a18b4f487003c36ebc1c872b43aa18cc30397'
 'src/Lumine.Library/LibraryRepository.SimilarityPending.cs'='6f78f1692481eeb0f7eeef92da7d735aa24c9615bb3834ef19aadb76a7f1638e'
 'src/Lumine.App/SimilarityAnalysisCoordinator.cs'='da79effbb1bebfd289937dd4ea2577d9e2d2171cd223e849426b43e70fa773dd'
 'src/Lumine.App/SimilarityReviewSession.cs'='170cb7dafa904800ac1e54228782404496e70117785bf065b02b1f102bbeb39f'
 'src/Lumine.App/SimilaritySearchDialog.cs'='b8991923248da9a9e9ea2ace9e4ed4400b802584e13934e9ff58d0f90047a2b1'
 'src/Lumine.App/SimilarityRuntimeSmoke.cs'='cd6cce0e3b177e9fded0022e1104ac395052a1eb477dbf5cbf0f2a771acb5356'
}
foreach ($p in $expected.Keys) {
 if ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expected[$p]) { throw "Integration source mismatch: $p" }
}
git diff --check
if ($LASTEXITCODE -ne 0) { throw 'Unexpected whitespace' }
