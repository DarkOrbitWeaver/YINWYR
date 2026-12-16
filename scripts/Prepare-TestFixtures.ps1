param(
    [switch]$ForceDownload
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$fixtureRoot = Join-Path $root 'artifacts/test-fixtures'

$fixtures = @(
    @{ Path = 'mls/crypto-basics.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/crypto-basics.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/crypto-basics.json'; Sha256 = '17CFCF89AF9F51D0F2AA7AF77F6F9EC99376A039214B6D42A6F11646B83E8C29' },
    @{ Path = 'mls/deserialization.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/deserialization.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/deserialization.json'; Sha256 = '1E394706E79F77DF71454E5970F2AA736D4AB8B6C7E3219DD5609992388A953E' },
    @{ Path = 'mls/key-schedule.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/key-schedule.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/key-schedule.json'; Sha256 = '05AA9A68BD2538ACE72D8C53375984CC728EF62220EBF314DF675708546D97A7' },
    @{ Path = 'mls/psk_secret.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/psk_secret.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/psk_secret.json'; Sha256 = '2B534969DBA0B65A04B7D790496AF5C0CCDB472B3FC4CA25C8C82DF3E8523784' },
    @{ Path = 'mls/transcript-hashes.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/transcript-hashes.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/transcript-hashes.json'; Sha256 = '58046B58FBD98519B4E60953A105F550E4B427E2B140EA67DEDCB751260EECB8' },
    @{ Path = 'mls/tree-math.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/tree-math.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/tree-math.json'; Sha256 = '27F04891F56106593B74B674445F01B845E173953770C084DEB2F8CF5592E2FC' },
    @{ Path = 'mls/tree-operations.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/tree-operations.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/tree-operations.json'; Sha256 = '9A25F8720714D1256BA2DAD8D83A660BA0BAE0D33ED15C682B9D74A5D67AAD0A' },
    @{ Path = 'mls/tree-validation.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/tree-validation.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/tree-validation.json'; Sha256 = 'B66A432D93B520623F0640835ED43B9DFC95E116B8BE081D81581D7C11E67A37' },
    @{ Path = 'mls/passive-client-welcome.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/passive-client-welcome.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/passive-client-welcome.json'; Sha256 = '92EBB04B67B1ACA4290965AE363650921842CEEBE275BD79A2733414078D849C' },
    @{ Path = 'mls/passive-client-random.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/passive-client-random.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/passive-client-random.json'; Sha256 = '0095D863E9D316872E237FC708DEBCD20BA2687EE905A3E831F97DD3E578D3C1' },
    @{ Path = 'mls/passive-client-handling-commit.json'; Local = 'Scratchpad/Tests/mls-implementations/test-vectors/passive-client-handling-commit.json'; Url = 'https://raw.githubusercontent.com/mlswg/mls-implementations/66e31c515528f7e69c4ad440fcedb733f4b0bf33/test-vectors/passive-client-handling-commit.json'; Sha256 = 'B24949FDF857BF79D511F57504A8BDC7CE3247EB199684745E439C11B1A1DA21' },
    @{ Path = 'wycheproof/testvectors_v1/mldsa_44_verify_test.json'; Local = 'Scratchpad/Tests/wycheproof/testvectors_v1/mldsa_44_verify_test.json'; Url = 'https://raw.githubusercontent.com/C2SP/wycheproof/cb2308fa39a7451e03405ef4796d62dc9924d82d/testvectors_v1/mldsa_44_verify_test.json'; Sha256 = 'F70759C95146FF3057AE9708438F6E8D25BA822E3AF11D2E87BB20D9A9C39D0E' },
    @{ Path = 'hpke-pq/test-vectors.json'; Local = 'Scratchpad/Tests/hpke-pq/test-vectors.json'; Url = 'https://raw.githubusercontent.com/hpkewg/hpke-pq/6433c8fce0b8b749dfc86c1095081a88698ccfab/test-vectors.json'; Sha256 = '35C59F4A0132E5631E50AC039D8CA3A72E99F5E92DFD94D45338D6AE243F613C' }
)

New-Item -ItemType Directory -Path $fixtureRoot -Force | Out-Null

foreach ($fixture in $fixtures) {
    $destination = Join-Path $fixtureRoot $fixture.Path
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null

    if (-not $ForceDownload -and (Test-Path -LiteralPath $destination)) {
        $existingHash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
        if ($existingHash -eq $fixture.Sha256) {
            Write-Host "Verified cached fixture: $($fixture.Path)"
            continue
        }
        Remove-Item -LiteralPath $destination -Force
    }

    $localSource = Join-Path $root $fixture.Local
    if (-not $ForceDownload -and (Test-Path -LiteralPath $localSource)) {
        Copy-Item -LiteralPath $localSource -Destination $destination -Force
    }
    else {
        Invoke-WebRequest -Uri $fixture.Url -OutFile $destination -TimeoutSec 90 -UseBasicParsing
    }

    $actualHash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    if ($actualHash -ne $fixture.Sha256) {
        Remove-Item -LiteralPath $destination -Force
        throw "SHA-256 mismatch for $($fixture.Path). Expected $($fixture.Sha256); received $actualHash."
    }

    Write-Host "Verified fixture: $($fixture.Path)"
}

Write-Host "Verified $($fixtures.Count) pinned public test fixtures in $fixtureRoot"
