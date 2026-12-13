[CmdletBinding()]
param(
    [string] $Python = 'python',
    [string] $Dotnet,
    [string] $ResultsDirectory
)

$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path $PSScriptRoot -Parent
$repositoryRoot = Split-Path $sourceRoot -Parent
if (-not $Dotnet) {
    $localSdk = Join-Path $repositoryRoot '.dotnet/dotnet.exe'
    $Dotnet = if (Test-Path -LiteralPath $localSdk -PathType Leaf) { $localSdk } else { 'dotnet' }
}
# Resolve before changing directory, including when callers supply relative paths.
$Dotnet = (Get-Command $Dotnet -CommandType Application -ErrorAction Stop).Source
$Python = (Get-Command $Python -CommandType Application -ErrorAction Stop).Source
$dotnetRoot = Split-Path $Dotnet -Parent

function Invoke-Checked {
    param([string] $Command, [string[]] $Arguments)
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        $code = $LASTEXITCODE
        throw "Command failed with exit code $code : $Command $($Arguments -join ' ')"
    }
}

if (-not $ResultsDirectory) {
    $ResultsDirectory = Join-Path $sourceRoot ('TestResults/windows-' + [guid]::NewGuid().ToString('N'))
}
$null = New-Item -ItemType Directory -Force -Path $ResultsDirectory
$ResultsDirectory = (Resolve-Path $ResultsDirectory).Path
if (Get-ChildItem -Path $ResultsDirectory -Filter '*.trx' -Recurse | Select-Object -First 1) {
    throw 'Use an empty results directory so old reports cannot mask a failed run.'
}
$scratch = Join-Path $sourceRoot ('TestResults/tmp-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch
$originalTemp = $env:TEMP
$originalTmp = $env:TMP
$originalTmpDir = $env:TMPDIR
$originalPython = $env:CRA_TEST_PYTHON
$originalPath = $env:PATH
$originalDotnetRoot = $env:DOTNET_ROOT
$originalDotnetHost = $env:DOTNET_HOST_PATH
Push-Location $sourceRoot
try {
    $env:TEMP = $scratch
    $env:TMP = $scratch
    $env:TMPDIR = $scratch
    # Tool and apphost child processes must use the same SDK/runtime installation.
    $env:PATH = $dotnetRoot + [IO.Path]::PathSeparator + $originalPath
    $env:DOTNET_ROOT = $dotnetRoot
    $env:DOTNET_HOST_PATH = $Dotnet
    # Share the selected interpreter with the .NET process bridge contract tests.
    $pythonPath = & $Python -B -c 'import sys; print(sys.executable)'
    if ($LASTEXITCODE -ne 0 -or -not $pythonPath) { throw 'Select a working Python interpreter with -Python.' }
    $env:CRA_TEST_PYTHON = $pythonPath.Trim()
    Write-Host "Reports: $ResultsDirectory"
    Invoke-Checked $Python @('-B', '-m', 'unittest', 'discover', '-s', 'windows-dev/tests', '-p', 'test_*.py')
    Invoke-Checked $Python @('-B', '-m', 'unittest', 'discover', '-s', 'CRA.RagService/Bridge/tests', '-p', 'test_*.py')
    Invoke-Checked $Dotnet @('restore', 'CRA.RagChatbot.sln', '--disable-parallel')
    Invoke-Checked $Dotnet @('build', 'CRA.RagChatbot.sln', '--no-restore', '--disable-build-servers', '-m:1')
    Invoke-Checked $Dotnet @('format', 'CRA.RagChatbot.sln', '--verify-no-changes', '--no-restore')
    Invoke-Checked $Dotnet @('test', 'CRA.RagChatbot.sln', '--no-build', '--no-restore', '-m:1', '--logger', 'trx', '--results-directory', $ResultsDirectory)
    Invoke-Checked $Python @('-B', 'operations/validate-results.py', $ResultsDirectory)
    Invoke-Checked 'git' @('diff', '--check')
}
finally {
    $env:TEMP = $originalTemp
    $env:TMP = $originalTmp
    $env:TMPDIR = $originalTmpDir
    $env:CRA_TEST_PYTHON = $originalPython
    $env:PATH = $originalPath
    $env:DOTNET_ROOT = $originalDotnetRoot
    $env:DOTNET_HOST_PATH = $originalDotnetHost
    Pop-Location
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction Continue
}
