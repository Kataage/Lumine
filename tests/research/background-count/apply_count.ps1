$ErrorActionPreference='Stop'
./tests/research/background-sidecar/apply_sidecar.ps1
$repo='src/Lumine.Library/LibraryRepository.SimilarityBackground.cs'
$smoke='tests/Lumine.Library.Smoke/SimilarityBackgroundPersistenceSmoke.cs'
if ((Get-FileHash -LiteralPath $repo -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'cff430b48672710e48c9f09d9df1bb21ef6679749e1bdd7c6adfb6c6cc7c199f') { throw 'Reference repository changed' }
if ((Get-FileHash -LiteralPath $smoke -Algorithm SHA256).Hash.ToLowerInvariant() -ne '91490a7f3a1ccfa91626c73e9dde9bb54a5f02b187b16ed0887368af81112234') { throw 'Reference smoke changed' }
$source='tests/research/background-count/CountRepository.cs'
$test='tests/research/background-count/CountSmoke.cs'
if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant() -ne 'a874b45f56b1b0bac92b8d6a0d3b2a015907672b80d270788c6746e72558ef05') { throw 'Snapshot candidate changed' }
if ((Get-FileHash -LiteralPath $test -Algorithm SHA256).Hash.ToLowerInvariant() -ne '7de9daa1263b7b507e7ab39660084a2db9e763eadd0cf4240f66fd6682d064c4') { throw 'Snapshot smoke changed' }
Copy-Item -LiteralPath $source -Destination $repo -Force
Copy-Item -LiteralPath $test -Destination $smoke -Force
