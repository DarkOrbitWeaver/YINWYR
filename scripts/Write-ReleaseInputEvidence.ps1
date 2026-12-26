param(
    [Parameter(Mandatory)] [string]$ArtifactDirectory,
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'android-arm64')] [string]$Runtime,
    [Parameter(Mandatory)] [ValidatePattern('^[0-9a-f]{40}$')] [string]$Commit,
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+$')] [string]$Version,
    [Parameter(Mandatory)] [ValidatePattern('^\d+$')] [string]$RunId,
    [Parameter(Mandatory)] [ValidatePattern('^\d+$')] [string]$RunAttempt
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$head = git -C $repository rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $Commit) { throw 'The checkout does not match the reviewed commit.' }

$directory = (Resolve-Path -LiteralPath $ArtifactDirectory).ProviderPath
if (-not (Get-ChildItem -LiteralPath $directory -File -Recurse)) { throw 'The build output directory is empty.' }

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
[ordered]@{
    commit = $Commit
    version = $Version
    runtime = $Runtime
    dotnetSdk = $sdk
    runId = $RunId
    runAttempt = $RunAttempt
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
