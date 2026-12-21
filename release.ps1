# Makes a release: builds, zips and signs it. Publishes nothing: upload the three files to GitHub by hand.
#   .\release.ps1            makes StarTelemetry-<version>.zip, SHA256SUMS and SHA256SUMS.sig in release\<version>
#   .\release.ps1 -NewKey    makes the release key, once. The private half never goes near git or GitHub.
param([switch]$NewKey, [string]$KeyFile = "$HOME\StarTelemetryReleaseKey\release-key.xml")
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if ($NewKey) {
    if ((Test-Path $KeyFile) -or (Test-Path src\Shared\update-key.xml)) { throw "There already is a key. A new one would stop every installed copy from accepting updates." }
    $rsa = [Security.Cryptography.RSACng]::new(3072)
    New-Item -ItemType Directory -Force (Split-Path $KeyFile) | Out-Null
    [IO.File]::WriteAllText($KeyFile, $rsa.ToXmlString($true))
    [IO.File]::WriteAllText("$PWD\src\Shared\update-key.xml", $rsa.ToXmlString($false))
    "Private key: $KeyFile`nKeep a copy in a password manager. Without it, no update can be made that installed copies accept."
    return
}

dotnet build src\Bridge\StarTelemetry.csproj -c Release -v quiet --nologo
if ($LASTEXITCODE) { throw 'The build failed.' }
$version = ([version](Get-Item dist\StarTelemetry.exe).VersionInfo.FileVersion).ToString(3)

# The tag, if it is there already, must be this very commit.
$tag = git tag -l "v$version"
if ($tag -and (git rev-list -n 1 $tag) -ne (git rev-parse HEAD)) { throw "Tag v$version belongs to another commit. Raise the version in Directory.Build.props." }
if (git status --porcelain --untracked-files=no) { Write-Warning 'There are changes that are not committed. They are in this zip.' }

$out = "$PWD\release\$version"
New-Item -ItemType Directory -Force $out | Out-Null
$stage = Join-Path $env:TEMP ('StarTelemetry-' + [guid]::NewGuid().ToString('N'))
$zip = "$out\StarTelemetry-$version.zip"
try {
    New-Item -ItemType Directory "$stage\StarTelemetry" | Out-Null
    Copy-Item dist\*, README.md "$stage\StarTelemetry"
    if (Test-Path $zip) { Remove-Item $zip }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
    # Added one by one: Windows PowerShell writes folder names with backslashes otherwise.
    try { Get-ChildItem "$stage\StarTelemetry" | ForEach-Object { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $_.FullName, "StarTelemetry/$($_.Name)") } }
    finally { $archive.Dispose() }
}
finally { Remove-Item -Recurse -Force $stage }

$sums = [Text.Encoding]::ASCII.GetBytes("$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())  StarTelemetry-$version.zip`n")
[IO.File]::WriteAllBytes("$out\SHA256SUMS", $sums)
$sha = [Security.Cryptography.HashAlgorithmName]::SHA256; $padding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
$rsa = [Security.Cryptography.RSACng]::new(); $rsa.FromXmlString([IO.File]::ReadAllText($KeyFile))
$signature = $rsa.SignData($sums, $sha, $padding)
# Checked with the key that is built into the programs, so a mix-up shows here and not on players' PCs.
$public = [Security.Cryptography.RSACng]::new(); $public.FromXmlString([IO.File]::ReadAllText("$PWD\src\Shared\update-key.xml"))
if (-not $public.VerifyData($sums, $signature, $sha, $padding)) { throw 'The release key does not belong to update-key.xml.' }
[IO.File]::WriteAllText("$out\SHA256SUMS.sig", [Convert]::ToBase64String($signature) + "`n")
"Ready for the release with tag v${version}: StarTelemetry-$version.zip, SHA256SUMS and SHA256SUMS.sig in $out"
