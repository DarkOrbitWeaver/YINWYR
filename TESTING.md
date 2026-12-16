# Test setup

## Core and cryptographic tests

The core test suite uses published MLS, HPKE-PQ and Wycheproof test vectors. They are fetched on demand from pinned upstream commits rather than copied into this repository or stored in private project scratch space.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Prepare-TestFixtures.ps1
dotnet test tests/Yinwyr.Core.Tests/Yinwyr.Core.Tests.csproj -c Release
```

The fixture script verifies every downloaded file against a pinned SHA-256 digest and stores the results under `artifacts/test-fixtures/`, which is ignored by Git. `-ForceDownload` bypasses local fixture caches and downloads directly from the pinned upstream revisions. Use `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Prepare-TestFixtures.ps1 -ForceDownload` to verify the network download path.

Sources:

- MLS working-group test vectors: `mlswg/mls-implementations` at `66e31c515528f7e69c4ad440fcedb733f4b0bf33`.
- HPKE post-quantum test vectors: `hpkewg/hpke-pq` at `6433c8fce0b8b749dfc86c1095081a88698ccfab`.
- ML-DSA-44 verification vectors: `C2SP/wycheproof` at `cb2308fa39a7451e03405ef4796d62dc9924d82d` (Apache-2.0).

These deterministic vectors intentionally contain test keys and test secrets. They are public test data only and must never be reused for real accounts, devices or messages.

## Cloudflare Worker tests

```powershell
Set-Location server
npm ci
npm run typecheck
npm test
```

The owner-only extended enrollment interoperability fixture is kept in ignored local scratch space. It is not a dependency of the public Worker test suite and is not included in the repository.
