param(
    [Parameter(Mandatory)] [string]$ArtifactDirectory,
    [Parameter(Mandatory)] [string]$CoreAssembly,
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'android-arm64')] [string]$Runtime,
    [Parameter(Mandatory)] [ValidatePattern('^[0-9a-f]{40}$')] [string]$Commit,
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$')] [string]$Version,
    [string]$AndroidVersionCode = '',
    [Parameter(Mandatory)] [ValidatePattern('^\d+$')] [string]$RunId,
    [Parameter(Mandatory)] [ValidatePattern('^\d+$')] [string]$RunAttempt
)

$ErrorActionPreference = 'Stop'
if ($Version -match '(^|\.)0\d') { throw 'Version numbers must not have leading zeros.' }
if ($Runtime -eq 'android-arm64' -and ($AndroidVersionCode -notmatch '^\d+$' -or [long]$AndroidVersionCode -le 1004)) {
    throw 'Android version code must be above 1004, the last shipped code.'
}
$repository = Split-Path -Parent $PSScriptRoot
$head = git -C $repository rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $Commit) { throw 'The checkout does not match the reviewed commit.' }

$directory = (Resolve-Path -LiteralPath $ArtifactDirectory).ProviderPath
if (-not (Get-ChildItem -LiteralPath $directory -File -Recurse)) { throw 'The build output directory is empty.' }

$expected = [ordered]@{
    YinwyrServiceOrigin = $env:YinwyrServiceOrigin
    YinwyrWitnessOrigin = $env:YinwyrWitnessOrigin
    YinwyrWitnessPublicKey = $env:YinwyrWitnessPublicKey
}
if ($Runtime -eq 'android-arm64') {
    $expected.YinwyrAndroidSigningCertificateHash = $env:YinwyrAndroidSigningCertificateHash
}

$compiled = @{}
$assemblyPath = (Resolve-Path -LiteralPath $CoreAssembly).ProviderPath
$stream = [IO.File]::OpenRead($assemblyPath)
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        foreach ($handle in $reader.GetAssemblyDefinition().GetCustomAttributes()) {
            $attribute = $reader.GetCustomAttribute($handle)
            if ($attribute.Constructor.Kind.ToString() -ne 'MemberReference') { continue }
            $row = [System.Reflection.Metadata.Ecma335.MetadataTokens]::GetRowNumber($attribute.Constructor)
            $member = $reader.GetMemberReference([System.Reflection.Metadata.Ecma335.MetadataTokens]::MemberReferenceHandle($row))
            if ($member.Parent.Kind.ToString() -ne 'TypeReference') { continue }
            $row = [System.Reflection.Metadata.Ecma335.MetadataTokens]::GetRowNumber($member.Parent)
            $type = $reader.GetTypeReference([System.Reflection.Metadata.Ecma335.MetadataTokens]::TypeReferenceHandle($row))
            if ($reader.GetString($type.Namespace) -cne 'System.Reflection' -or
                $reader.GetString($type.Name) -cne 'AssemblyMetadataAttribute') { continue }
            $value = $reader.GetBlobReader($attribute.Value)
            if ($value.ReadUInt16() -ne 1) { throw 'Invalid build metadata.' }
            $name = $value.ReadSerializedString()
            if (!$expected.Contains($name)) { continue }
            if ($compiled.ContainsKey($name)) { throw "Duplicate build metadata for $name." }
            $compiled[$name] = $value.ReadSerializedString()
        }
    } finally { $pe.Dispose() }
} finally { $stream.Dispose() }
foreach ($name in $expected.Keys) {
    if ([string]::IsNullOrWhiteSpace($expected[$name]) -or $compiled[$name] -cne $expected[$name]) {
        throw "Missing or mismatched build metadata for $name."
    }
}

$manifest = Join-Path $directory 'SHA256SUMS'
$metadata = Join-Path $directory 'build-inputs.json'
$inventory = Join-Path $directory 'nuget-locks'
foreach ($path in $manifest, $metadata, $inventory) {
    if (Test-Path -LiteralPath $path) { throw 'Build input evidence already exists in the output directory.' }
}

$hostProject = if ($Runtime -eq 'win-x64') { 'Yinwyr.Desktop' } else { 'Yinwyr.Android' }
$projects = 'Yinwyr.Core', 'Yinwyr', $hostProject
$locks = foreach ($project in $projects) {
    $name = "packages.$Runtime.lock.json"
    $relative = "src/$project/$name"
    git -C $repository cat-file -e "${Commit}:$relative"
    if ($LASTEXITCODE -ne 0) { throw "Missing committed release lock: $relative" }
    git -C $repository diff --quiet $Commit -- $relative
    if ($LASTEXITCODE -ne 0) { throw "Release lock changed during the build: $relative" }
    $destination = Join-Path $inventory $project
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    Copy-Item -LiteralPath (Join-Path $repository $relative) -Destination $destination
    "nuget-locks/$project/$name"
}

$sdk = dotnet --version
if ($LASTEXITCODE -ne 0) { throw 'Could not determine the .NET SDK version.' }
$androidCode = $null
if ($Runtime -eq 'android-arm64') { $androidCode = [long]$AndroidVersionCode }
[ordered]@{
    commit = $Commit
    version = $Version
    androidVersionCode = $androidCode
    runtime = $Runtime
    dotnetSdk = $sdk
    runId = $RunId
    runAttempt = $RunAttempt
    service = $expected
    nugetLocks = @($locks)
} | ConvertTo-Json | Set-Content -LiteralPath $metadata -Encoding utf8

[string[]]$files = Get-ChildItem -LiteralPath $directory -File -Recurse | ForEach-Object {
    [IO.Path]::GetRelativePath($directory, $_.FullName).Replace('\', '/')
}
[Array]::Sort($files, [StringComparer]::Ordinal)
$lines = foreach ($file in $files) {
    if ($file -match '[\r\n]') { throw 'The output contains a filename with a line break.' }
    $hash = (Get-FileHash -LiteralPath (Join-Path $directory $file) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $file"
}
[IO.File]::WriteAllText($manifest, ($lines -join "`n") + "`n")
