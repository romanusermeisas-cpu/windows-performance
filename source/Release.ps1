#requires -Version 5.1
[CmdletBinding()]
param([string]$OutputDirectory,
      [ValidateRange(1,240)][int]$CheckTimeoutMinutes = 30)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression.FileSystem
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $project 'dist' }
$destination = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$runId = [Guid]::NewGuid().ToString('N')
$evidence = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) "WindowsPerformance-$runId")).FullName
$exeName = 'WindowsPerformance.exe'
$exe = Join-Path $evidence $exeName
$pending = Join-Path $destination (".$runId.tmp")

function Invoke-ReleaseCheck($program, $mode, $output, $report, $footer) {
    $process = Start-Process -FilePath $program -ArgumentList $mode,('"{0}"' -f $output) -WorkingDirectory (Split-Path $program) -PassThru -WindowStyle Hidden
    try {
        if (!$process.WaitForExit($CheckTimeoutMinutes * 60000)) {
            $process.Kill()
            throw "$mode exceeded $CheckTimeoutMinutes minutes. See $evidence for diagnostics."
        }
        if ($process.ExitCode -ne 0) {
            throw "$mode failed (exit $($process.ExitCode)). See $evidence for diagnostics."
        }
    } finally { $process.Dispose() }
    if (!(Test-Path -LiteralPath $output -PathType Leaf) -or (Get-Content -LiteralPath $report -Tail 1 -Encoding UTF8) -notmatch $footer) {
        throw "$mode did not produce its completion report in $evidence."
    }
}

Write-Host "Verification files: $evidence"
try {
    & (Join-Path $PSScriptRoot 'Build.cmd') $exe
    if ($LASTEXITCODE -ne 0) { throw "Compiler exited with $LASTEXITCODE." }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid product version: $version" }
    [xml]$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'app.manifest') -Raw
    if ($manifest.assembly.assemblyIdentity.version -ne "$version.0") { throw 'Manifest and executable versions differ.' }
    $files = [ordered]@{
        'WindowsPerformance.exe' = $exe
        'README-RU.html' = Join-Path $project 'README-RU.html'
        'favicon.ico' = Join-Path $project 'favicon.ico'
        'source/Roomy-LICENSE.txt' = Join-Path $PSScriptRoot 'Roomy-LICENSE.txt'
    }
    $hashes = [ordered]@{}
    foreach ($name in $files.Keys) { $hashes[$name] = (Get-FileHash -LiteralPath $files[$name] -Algorithm SHA256).Hash }
    $checksum = Join-Path $evidence 'SHA256SUMS.txt'
    $lines = foreach ($name in $hashes.Keys) { "$($hashes[$name])  $name" }
    [IO.File]::WriteAllLines($checksum, [string[]]$lines, (New-Object Text.UTF8Encoding($false)))
    $files['SHA256SUMS.txt'] = $checksum
    $hashes['SHA256SUMS.txt'] = (Get-FileHash -LiteralPath $checksum).Hash

    $archive = [IO.Compression.ZipFile]::Open($pending, 'Create')
    try {
        foreach ($name in $files.Keys) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $files[$name], $name)
        }
    } finally { $archive.Dispose() }
    $unpacked = Join-Path $evidence 'package'
    [IO.Compression.ZipFile]::ExtractToDirectory($pending, $unpacked)
    foreach ($name in $files.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $unpacked $name)).Hash -ne $hashes[$name]) { throw "Package verification failed: $name" }
    }
    $tested = Join-Path $unpacked $exeName
    $core = Join-Path $evidence 'Core-Tests.txt'
    # Both suites exercise the same Windows change lock. Run them in order.
    Invoke-ReleaseCheck $tested '--self-test' $core $core '^COMPLETE: [1-9]\d* checks passed\.'
    Invoke-ReleaseCheck $tested '--render' (Join-Path $evidence 'Interface-Preview.png') (Join-Path $evidence 'ui-tests.txt') '^COMPLETE: [1-9]\d* UI checks passed;'

    $final = Join-Path $destination "WindowsPerformance-$version-win-x64.zip"
    if ([IO.File]::Exists($final)) {
        [IO.File]::Replace($pending, $final, [System.Management.Automation.Language.NullString]::Value)
    } else { [IO.File]::Move($pending, $final) }
    [PSCustomObject]@{ Archive = $final; SHA256 = (Get-FileHash -LiteralPath $final).Hash; Verification = $evidence }
} finally {
    if ([IO.File]::Exists($pending)) { [IO.File]::Delete($pending) }
}
