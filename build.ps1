#requires -Version 5
<#
    DshGoWinSshPatch build script
    用 .NET Framework 自带的 csc 编译单文件 exe（无需 SDK、无外部依赖）
#>
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$src  = Join-Path $root 'src\Program.cs'
$outDir = Join-Path $root 'build'
$exe  = Join-Path $outDir 'DshGoWinSshPatch.exe'

$cscCandidates = @(
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe',
    'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw 'csc.exe not found (need .NET Framework 4.x)' }

New-Item -ItemType Directory -Force -Path $outDir | Out-Null

Write-Host "[build] csc : $csc"
Write-Host "[build] src : $src"
Write-Host "[build] out : $exe"

& $csc /nologo /target:exe /optimize+ /platform:anycpu `
    /r:System.dll /r:System.ServiceProcess.dll `
    /out:"$exe" "$src"

if ($LASTEXITCODE -ne 0) { throw "compile failed ($LASTEXITCODE)" }

$f = Get-Item $exe
Write-Host ("[build] OK  {0}  ({1} bytes)" -f $f.Name, $f.Length)
Write-Host ("[build] sha256 = " + (Get-FileHash $exe -Algorithm SHA256).Hash.ToLower())
