#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Publishes TotpTools as a single self-contained TotpTools.exe (WinForms).

.DESCRIPTION
  The WinForms build brings ZXing (pure managed) and GDI+ (part of Windows), so
  there is no native asset to unpack: the published exe extracts nothing to
  %TEMP% and needs no files beside it.

.PARAMETER Output
  Where to write the exe. Default: <project>\dist

.EXAMPLE
  .\Build-SingleExe.ps1
  .\Build-SingleExe.ps1 -Output D:\Tools
#>
[CmdletBinding()]
param(
    [string]$Output
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $MyInvocation.MyCommand.Path
$winProject = Join-Path $project 'src\TotpTools.Win\TotpTools.Win.csproj'
if (-not $Output) { $Output = Join-Path $project 'dist' }
$staging = Join-Path $project 'publish'

Write-Host 'Publishing self-contained single file (WinForms)...' -ForegroundColor Cyan
if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }

& dotnet publish $winProject -c Release -o $staging -p:PublishSingleFile=true --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $staging 'TotpTools.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Expected $exe to exist after publish." }

# Any stray .pdb or .xml would defeat the point; drop them if a package adds one.
$leftovers = Get-ChildItem -LiteralPath $staging -File | Where-Object { $_.Extension -in '.pdb', '.xml' }
foreach ($f in $leftovers) {
    Write-Host "  dropping $($f.Name) ($([math]::Round($f.Length/1MB,1)) MB)" -ForegroundColor DarkGray
    Remove-Item -LiteralPath $f.FullName -Force
}

if (-not (Test-Path -LiteralPath $Output)) { New-Item -ItemType Directory -Path $Output -Force | Out-Null }
$target = Join-Path $Output 'TotpTools.exe'
Copy-Item -LiteralPath $exe -Destination $target -Force

$size = [math]::Round((Get-Item -LiteralPath $target).Length / 1MB, 1)
$count = (Get-ChildItem -LiteralPath $staging -Recurse -File | Measure-Object).Count

Write-Host ''
Write-Host "  $target" -ForegroundColor Green
Write-Host "  $size MB, single file" -ForegroundColor DarkGray
if ($count -ne 1) { Write-Warning "The staging folder still holds $count files; only the exe was copied." }
