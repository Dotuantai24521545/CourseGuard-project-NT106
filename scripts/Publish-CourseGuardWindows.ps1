param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][uri]$ApiUrl,
    [string]$OutputDirectory = '.local/releases',
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw 'Use a three-part version, for example 1.0.0.'
}
if (!$ApiUrl.IsAbsoluteUri -or $ApiUrl.Scheme -ne 'https' -or $ApiUrl.UserInfo) {
    throw 'The Windows release requires an HTTPS API URL without credentials.'
}

$repo = Split-Path $PSScriptRoot -Parent
$output = New-Item -ItemType Directory -Path $OutputDirectory -Force
$work = New-Item -ItemType Directory -Path (Join-Path $output.FullName ('build-' + [Guid]::NewGuid().ToString('N')))
$client = Join-Path $work.FullName 'CourseGuard'
$zip = Join-Path $output.FullName 'CourseGuard-Windows-x64.zip'
$stagedZip = Join-Path $work.FullName 'staged.zip'
$publishArgs = @('publish', (Join-Path $repo 'CourseGuard/CourseGuard/CourseGuard.csproj'),
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version", '-o', $client)
if ($NoRestore) { $publishArgs += '--no-restore' }
try {
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw 'Windows app publish failed.' }

    # Publish can copy the developer's .env. Replace it with the one allowed client setting.
    Set-Content -LiteralPath (Join-Path $client '.env') -Encoding Ascii -Value ('COURSEGUARD_API_URL=' + $ApiUrl.AbsoluteUri.TrimEnd('/'))
    Set-Content -LiteralPath (Join-Path $client '.courseguard-release') -Encoding Ascii -Value $Version
    $unexpected = Get-ChildItem -LiteralPath $client -Recurse -Force -File -Filter '.env*' |
        Where-Object FullName -NE (Join-Path $client '.env')
    if ($unexpected) { throw 'Package contains unexpected environment files.' }
    Compress-Archive -LiteralPath $client -DestinationPath $stagedZip
    Move-Item -LiteralPath $stagedZip -Destination $zip -Force
    Get-FileHash -LiteralPath $zip -Algorithm SHA256
} finally {
    if ((Split-Path $work.FullName -Parent) -eq $output.FullName -and $work.Name -match '^build-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}
