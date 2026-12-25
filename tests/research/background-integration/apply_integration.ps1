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
if ((Get-FileHash -LiteralPath $patch -Algorithm SHA256).Hash.ToLowerInvariant() -ne '11da556d50980009831b62cc44aa5a65f6bd66cf0fc4941b33ab88c2c26bdb52') { throw 'Integration patch mismatch' }
git apply --check $patch
if ($LASTEXITCODE -ne 0) { throw 'Integration patch check failed' }
git apply $patch
if ($LASTEXITCODE -ne 0) { throw 'Integration patch failed' }
$expected = @{
 'src/Lumine.Library/LibraryRepository.SimilarityBackground.cs'='25743010991ac8237676338d343a18b4f487003c36ebc1c872b43aa18cc30397'
 'src/Lumine.Library/LibraryRepository.SimilarityPending.cs'='6f78f1692481eeb0f7eeef92da7d735aa24c9615bb3834ef19aadb76a7f1638e'
 'src/Lumine.App/SimilarityAnalysisCoordinator.cs'='5354b63a7d96f40b000c81a6a21487b4feddff1ad412962a18c598a2125f44f0'
 'src/Lumine.App/SimilarityReviewSession.cs'='170cb7dafa904800ac1e54228782404496e70117785bf065b02b1f102bbeb39f'
 'src/Lumine.App/SimilaritySearchDialog.cs'='b8991923248da9a9e9ea2ace9e4ed4400b802584e13934e9ff58d0f90047a2b1'
 'src/Lumine.App/SimilarityRuntimeSmoke.cs'='cd6cce0e3b177e9fded0022e1104ac395052a1eb477dbf5cbf0f2a771acb5356'
}
foreach ($p in $expected.Keys) {
 if ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expected[$p]) { throw "Integration source mismatch: $p" }
}
git diff --check
if ($LASTEXITCODE -ne 0) { throw 'Unexpected whitespace' }
