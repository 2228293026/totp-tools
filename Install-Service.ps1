#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Builds the single-file exe and adds it to the Startup folder.

.DESCRIPTION
  A WinForms app does not need a background service, a port or a scheduled task:
  adding a shortcut to the per-user Startup folder is enough, and it needs no
  admin rights.

.PARAMETER SkipBuild
  Reuse the existing dist\TotpTools.exe instead of publishing again.

.PARAMETER Remove
  Remove the startup shortcut.

.EXAMPLE
  .\Install-Service.ps1
  .\Install-Service.ps1 -Remove
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path $project 'dist'
$exe = Join-Path $distDir 'TotpTools.exe'
$startup = [Environment]::GetFolderPath('Startup')
$link = Join-Path $startup 'TotpTools.lnk'

if ($Remove) {
    Write-Host 'Removing TotpTools autostart...' -ForegroundColor Cyan
    if (Test-Path -LiteralPath $link) {
        Remove-Item -LiteralPath $link -Force
        Write-Host '  startup shortcut removed' -ForegroundColor Green
    }
    else {
        Write-Host '  no startup shortcut found' -ForegroundColor DarkGray
    }
    Get-Process -Name TotpTools -ErrorAction SilentlyContinue | ForEach-Object {
        Stop-Process -Id $_.Id -Force
        Write-Host "  stopped pid $($_.Id)" -ForegroundColor DarkGray
    }
    Write-Host 'Done.' -ForegroundColor Green
    return
}

if (-not $SkipBuild) {
    & (Join-Path $project 'Build-SingleExe.ps1') -Output $distDir
    if ($LASTEXITCODE -ne 0) { throw "Build-SingleExe.ps1 failed with exit code $LASTEXITCODE" }
}

if (-not (Test-Path -LiteralPath $exe)) {
    throw "Expected $exe. Build it first with .\Build-SingleExe.ps1"
}

Write-Host 'Creating the logon shortcut...' -ForegroundColor Cyan
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($link)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $distDir
$shortcut.WindowStyle = 1
$shortcut.Description = 'Local TOTP toolbox'
$shortcut.Save()
Write-Host "  $link" -ForegroundColor DarkGray

Write-Host ''
Write-Host 'TotpTools will open at logon.' -ForegroundColor Green
Write-Host '  remove autostart with: .\Install-Service.ps1 -Remove' -ForegroundColor DarkGray
