$ErrorActionPreference = 'Stop'
$patch = 'tests/research/background-sidecar.patch'
if ((Get-FileHash -LiteralPath $patch -Algorithm SHA256).Hash.ToLowerInvariant() -ne '78e9bbe6f7f3c692f562247565322250bfa5327b0f6729aa839a04358a194ae1') { throw 'Sidecar patch mismatch' }
git apply --check $patch
if ($LASTEXITCODE -ne 0) { throw 'Sidecar patch check failed' }
git apply $patch
if ($LASTEXITCODE -ne 0) { throw 'Sidecar patch apply failed' }
$expected = @(
 'src/Lumine.Library/LibraryDatabase.cs',
 'src/Lumine.Library/LibraryRepository.Similarity.cs',
 'tests/Lumine.Library.Smoke/GenerationMetadataPersistenceSmoke.cs',
 'tests/Lumine.Library.Smoke/GenerationSearchMigrationSmoke.cs',
 'tests/Lumine.Library.Smoke/GenerationStorageIntegrationSmoke.cs',
 'tests/Lumine.Library.Smoke/Program.cs',
 'tests/Lumine.Library.Smoke/SavedSearchCatalogIdentitySmoke.cs',
 'tests/Lumine.Library.Smoke/SavedSearchPersistenceSmoke.cs',
 'tests/Lumine.Library.Smoke/SimilarityPersistenceSmoke.cs'
)
if (@(Compare-Object ($expected | Sort-Object) (@(git diff --name-only) | Sort-Object)).Count -ne 0) { throw 'Unexpected tracked files' }
$library = 'tests/research/background-sidecar/LibraryRepository.SimilarityBackground.cs'
$smoke = 'tests/research/background-sidecar/SimilarityBackgroundPersistenceSmoke.cs'
if ((Get-FileHash -LiteralPath $library -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'cff430b48672710e48c9f09d9df1bb21ef6679749e1bdd7c6adfb6c6cc7c199f') { throw 'Repository source mismatch' }
if ((Get-FileHash -LiteralPath $smoke -Algorithm SHA256).Hash.ToLowerInvariant() -ne '91490a7f3a1ccfa91626c73e9dde9bb54a5f02b187b16ed0887368af81112234') { throw 'Smoke source mismatch' }
Copy-Item -LiteralPath $library -Destination src/Lumine.Library/LibraryRepository.SimilarityBackground.cs
Copy-Item -LiteralPath $smoke -Destination tests/Lumine.Library.Smoke/SimilarityBackgroundPersistenceSmoke.cs
