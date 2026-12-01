#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$RemoteHost = '192.168.0.110',
    [string]$RemoteUser = 'nick',
    [string]$RemotePath = 'D:/game/black11/app',
    [string]$IdentityFile = (Join-Path $env:USERPROFILE '.ssh\id_ed25519_nick_1921680110'),
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'

function ConvertTo-PowerShellLiteral([string]$Value) {
    return "'" + $Value.Replace("'", "''") + "'"
}

function Invoke-SshPowerShell([string]$ScriptText, [string]$Destination) {
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($ScriptText))
    $sshArgs = @('-i', $IdentityFile, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15', $Destination,
        "powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand $encoded")
    $output = @(& ssh.exe @sshArgs 2>$null)
    if ($LASTEXITCODE -ne 0) {
        throw "SSH command failed with exit code $LASTEXITCODE."
    }
    return $output
}

function Send-ScpFile([string]$LocalFile, [string]$RemoteFile, [string]$Destination) {
    $scpDestination = '{0}:{1}' -f $Destination, $RemoteFile
    & scp.exe -i $IdentityFile -o BatchMode=yes -o ConnectTimeout=15 -- $LocalFile $scpDestination
    if ($LASTEXITCODE -ne 0) {
        throw "SCP upload failed: $LocalFile"
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $repoRoot 'BaoServer\BlazorServer.csproj'
$publishDirectory = Join-Path $repoRoot 'artifacts\black11\app-publish'
$destination = '{0}@{1}' -f $RemoteUser, $RemoteHost
$remotePath = $RemotePath.TrimEnd('/')
if (-not $remotePath.StartsWith('/') -and $remotePath -notmatch '^[A-Za-z]:/') {
    throw 'RemotePath must be an absolute D:/... or /... path.'
}
if ($remotePath -match '(^|/)\.\.?(/|$)' -or $remotePath.Split('/')[-1] -cne 'app') {
    throw 'RemotePath must point directly to an app directory and cannot contain . or ...'
}
$remoteWindowsPath = $remotePath.Replace('/', '\')
$excludedFiles = @(
    '*.pdb', '*.log',
    'appsettings.json', 'addon_config.json', 'frame_config.json', 'data_config.json',
    'decision-settings.json', 'input-backend.json'
)
$excludedDirectories = @('logs', 'training-data')
$tempId = [guid]::NewGuid().ToString('N')
$localManifest = Join-Path ([IO.Path]::GetTempPath()) "black11-$tempId.json"
$localArchive = Join-Path ([IO.Path]::GetTempPath()) "black11-$tempId.zip"
$remoteManifest = "$remotePath/.codex-sync-$tempId.json"
$remoteArchive = "$remotePath/.codex-sync-$tempId.zip"
$remoteManifestWin = $remoteManifest.Replace('/', '\')
$remoteArchiveWin = $remoteArchive.Replace('/', '\')

try {
    if (-not (Test-Path -LiteralPath $IdentityFile -PathType Leaf)) {
        throw "SSH private key not found: $IdentityFile"
    }
    if (-not $NoBuild) {
        Write-Host 'Publishing win-x64 Release...' -ForegroundColor Cyan
        & dotnet publish $projectFile -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=false -p:PublishTrimmed=false -o $publishDirectory
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory 'black11.exe') -PathType Leaf)) {
        throw "Published output is missing black11.exe: $publishDirectory"
    }

    $manifest = [Collections.Generic.List[object]]::new()
    foreach ($file in Get-ChildItem -LiteralPath $publishDirectory -Recurse -File) {
        $relative = $file.FullName.Substring($publishDirectory.Length).TrimStart([char[]]@('\', '/'))
        $segments = $relative -split '[\\/]'
        if (@($segments | Where-Object { $excludedDirectories -contains $_ }).Count -gt 0) { continue }
        if ($excludedFiles -contains $relative) { continue }
        $extension = [IO.Path]::GetExtension($relative)
        if (@($excludedFiles | Where-Object { $_.StartsWith('*.') -and $_.Substring(1) -eq $extension }).Count -gt 0) { continue }
        $manifest.Add([pscustomobject]@{
            Path = $relative.Replace('\', '/')
            Hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        })
    }
    if (-not ($manifest | Where-Object Path -eq 'black11.exe')) {
        throw 'The sync manifest does not include black11.exe.'
    }
    $manifest | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $localManifest -Encoding UTF8

    $remoteRootLiteral = ConvertTo-PowerShellLiteral $remoteWindowsPath
    $remoteManifestLiteral = ConvertTo-PowerShellLiteral $remoteManifestWin
    $preflightTemplate = @'
$root = __ROOT__
if (-not (Test-Path -LiteralPath $root -PathType Container)) { [Console]::Error.WriteLine('Remote app directory does not exist: ' + $root); exit 20 }
if (Get-Process -Name espidf,black -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith(($root.TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase) }) { [Console]::Error.WriteLine('Remote app is running; close it before updating.'); exit 21 }
$items = Get-Content -LiteralPath __MANIFEST__ -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($item in $items) {
    $relative = [string]$item.Path
    if ($relative -match '(^|/)\.\.?(/|$)') { [Console]::Error.WriteLine('Invalid path in sync manifest.'); exit 22 }
    $target = Join-Path $root ($relative.Replace('/', '\'))
    $same = $false
    if (Test-Path -LiteralPath $target -PathType Leaf) {
        $same = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq [string]$item.Hash
    }
    if (-not $same) {
        [Console]::Out.WriteLine([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($relative)))
    }
}
'@
    $preflight = $preflightTemplate.Replace('__ROOT__', $remoteRootLiteral).Replace('__MANIFEST__', $remoteManifestLiteral)

    if (-not $PSCmdlet.ShouldProcess("$destination`:$remotePath", 'Update files that differ over SSH/SCP')) {
        Write-Host "Published output: $publishDirectory"
        exit 0
    }
    Send-ScpFile $localManifest $remoteManifest $destination
    $encodedChangedPaths = @(Invoke-SshPowerShell $preflight $destination)
    $changedPaths = @($encodedChangedPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object {
        [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_.Trim()))
    })

    if ($changedPaths.Count -eq 0) {
        Write-Host 'Remote files are already current; nothing to upload.' -ForegroundColor Green
        $cleanup = "Remove-Item -LiteralPath $remoteManifestLiteral -Force -ErrorAction SilentlyContinue"
        [void](Invoke-SshPowerShell $cleanup $destination)
        exit 0
    }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::Open($localArchive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($relative in $changedPaths) {
            $source = Join-Path $publishDirectory ($relative.Replace('/', '\'))
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $source, $relative, [IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally { $archive.Dispose() }

    Send-ScpFile $localArchive $remoteArchive $destination
    $remoteArchiveLiteral = ConvertTo-PowerShellLiteral $remoteArchiveWin
    $applyTemplate = @'
$root = __ROOT__
$zip = __ARCHIVE__
Expand-Archive -LiteralPath $zip -DestinationPath $root -Force
$items = Get-Content -LiteralPath __MANIFEST__ -Raw -Encoding UTF8 | ConvertFrom-Json
$failed = @()
foreach ($item in $items) {
    $relative = ([string]$item.Path).Replace('/', '\')
    $target = Join-Path $root $relative
    if (-not (Test-Path -LiteralPath $target -PathType Leaf) -or
        (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne [string]$item.Hash) {
        $failed += [string]$item.Path
    }
}
if ($failed.Count -gt 0) { [Console]::Error.WriteLine('Verification failed: ' + ($failed -join ', ')); exit 23 }
Remove-Item -LiteralPath $zip -Force
Remove-Item -LiteralPath __MANIFEST__ -Force
[Console]::Out.WriteLine('UPDATE_OK')
'@
    $apply = $applyTemplate.Replace('__ROOT__', $remoteRootLiteral).
        Replace('__ARCHIVE__', $remoteArchiveLiteral).
        Replace('__MANIFEST__', $remoteManifestLiteral)
    $result = @(Invoke-SshPowerShell $apply $destination)
    if ($result -notcontains 'UPDATE_OK') { throw 'Remote post-upload verification failed.' }

    Write-Host "Updated $($changedPaths.Count) files:" -ForegroundColor Green
    $changedPaths | Sort-Object | ForEach-Object { Write-Host "  $_" }
}
finally {
    Remove-Item -LiteralPath $localManifest, $localArchive -Force -ErrorAction SilentlyContinue
}
