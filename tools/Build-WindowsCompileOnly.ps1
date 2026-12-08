#Requires -Version 7.4
# Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
# GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
# content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
<#
.SYNOPSIS
Build the two Windows x64 binaries for compiler review only.
.EXAMPLE
pwsh -File .\Build-WindowsCompileOnly.ps1 -Repository D:\src\KCT -Commit 1f9e549a84a6d3ba4ae5b1aad601a77fb76fc19b
.DESCRIPTION
Run on an authorized isolated Windows x64 runner in a VS x64 Developer PowerShell
with CMake, Ninja, MSVC, the Windows SDK, Git and .NET SDK 8 available.
Repository is an existing local clone with the specified commit reachable.
The script can live outside that clone. A fresh directory under TEMP contains
work (including the disposable checkout) and, only after verification,
NOT-INSTALLABLE. Results are for compile review. Release gates remain in
tools/Build-Installer.ps1. No installer, drop-in, signing or release upload.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit,
    [ValidatePattern('^[a-f0-9]{7,29}-[0-9]{10}$')][string]$BuildId
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or
    $env:VSCMD_ARG_TGT_ARCH -ne 'x64') { throw 'Use a Windows x64 runner and x64 VS Developer PowerShell.' }
$repo = (Resolve-Path -LiteralPath $Repository).ProviderPath
if (!(Test-Path -LiteralPath $repo -PathType Container)) { throw 'Expected a local Git repository.' }
$run = Join-Path ([IO.Path]::GetTempPath()) ('kct-compile-' + [guid]::NewGuid().ToString('N'))
$work = Join-Path $run 'work'
$src = Join-Path $work 'src'
$stage = Join-Path $work 'verified'
$out = Join-Path $run 'NOT-INSTALLABLE'
New-Item -ItemType Directory -Path $work | Out-Null
Write-Host "Compile workspace: $run"
function Assert-Source {
    $head = git -C $src rev-parse HEAD
    if ($head -cne $Commit -or (git -C $src status --porcelain --untracked-files=all)) {
        throw 'Source SHA or clean-worktree check failed.'
    }
}
function Assert-PeX64([string]$Path, [bool]$Dll) {
    $r = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($r.ReadUInt16() -ne 0x5a4d) { throw "Missing DOS header: $Path" }
        $r.BaseStream.Position = 0x3c
        $pe = $r.ReadInt32()
        if ($pe -lt 64 -or $pe -gt $r.BaseStream.Length - 26) { throw "Invalid PE offset: $Path" }
        $r.BaseStream.Position = $pe
        if ($r.ReadUInt32() -ne 0x4550 -or $r.ReadUInt16() -ne 0x8664) { throw "Expected AMD64 PE: $Path" }
        $r.BaseStream.Position = $pe + 22
        $flags = $r.ReadUInt16()
        if (!( $flags -band 2 ) -or ([bool]($flags -band 0x2000) -ne $Dll) -or $r.ReadUInt16() -ne 0x20b) {
            throw "Incorrect PE32+ image type: $Path"
        }
    } finally { $r.Dispose() }
}
git clone --local --no-checkout -- $repo $src
git -C $src checkout --detach $Commit
Assert-Source
$priorPath = $env:PATH
Push-Location $src
try {
    if ((dotnet --version) -notmatch '^8\.') { throw 'Select the .NET 8 SDK on this runner.' }
    $id = & ./tools/Write-BuildId.ps1 -Repo $src -Id $BuildId
    if ($id -notmatch '^[a-f0-9]{7,40}-[0-9]{10}$' -or !$Commit.StartsWith($id.Split('-')[0])) { throw 'Unexpected BUILD_ID.' }
    $native = Join-Path $work 'native'
    if (!$env:VCToolsInstallDir) { throw 'Missing VS toolset directory.' }
    $cl = (Get-Item -LiteralPath (Join-Path $env:VCToolsInstallDir 'bin/Hostx64/x64/cl.exe')).FullName
    # Ask CMake for the toolchain it actually configured, including compiler identity.
    $query = Join-Path $native '.cmake/api/v1/query'
    New-Item -ItemType Directory -Path $query | Out-Null
    New-Item -ItemType File -Path (Join-Path $query 'toolchains-v1') | Out-Null
    cmake -S native -B $native -G Ninja "-DCMAKE_CXX_COMPILER:FILEPATH=$cl" -DCMAKE_BUILD_TYPE=Release -DKCDMP_BUILD_EXPERIMENTS=OFF
    $reply = Join-Path $native '.cmake/api/v1/reply'
    $indices = @(Get-ChildItem -LiteralPath $reply -Filter 'index-*.json' -File)
    if ($indices.Count -ne 1) { throw 'Missing or ambiguous CMake configure reply.' }
    $index = Get-Content -Raw -LiteralPath $indices[0].FullName | ConvertFrom-Json
    $description = Get-Content -Raw -LiteralPath (Join-Path $reply $index.reply.'toolchains-v1'.jsonFile) | ConvertFrom-Json
    $cxx = @($description.toolchains | Where-Object language -CEQ 'CXX')
    if ($cxx.Count -ne 1) { throw 'Expected one configured C++ toolchain.' }
    $compiler = $cxx[0].compiler
    if ($compiler.id -cne 'MSVC' -or !$compiler.version -or (Get-Item -LiteralPath $compiler.path).FullName -ine $cl) {
        throw 'CMake did not confirm the selected Microsoft x64 cl.exe and its version.'
    }
    cmake --build $native --target KCDMP
    $env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;" + $env:PATH
    $publish = Join-Path $work 'helper'
    dotnet publish ./dotnet/KcdMp.SetupHost/KcdMp.SetupHost.csproj -c Release -r win-x64 -o $publish
    Assert-Source
    if ((Get-Content -LiteralPath BUILD_ID -Raw) -cne $id) { throw 'BUILD_ID changed during build.' }
    New-Item -ItemType Directory -Path $stage | Out-Null
    Copy-Item -LiteralPath (Join-Path $native 'KCDMP/KCDMP.dll'),(Join-Path $publish 'KcdMpSetup.exe') -Destination $stage
    $files = foreach ($name in 'KCDMP.dll','KcdMpSetup.exe') {
        $path = Join-Path $stage $name
        Assert-PeX64 $path ($name -eq 'KCDMP.dll')
        [ordered]@{ name = $name; bytes = (Get-Item -LiteralPath $path).Length; sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    }
    [ordered]@{ kind = 'compile-only'; installable = $false; releaseGatesRun = $false; commit = $Commit
        version = (Get-Content -LiteralPath VERSION -Raw).Trim(); buildId = $id; architecture = 'AMD64'; files = $files
        nativeCompiler = [ordered]@{ id = $compiler.id; version = $compiler.version; executable = 'cl.exe'
            sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $cl).Hash }
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stage 'manifest.json') -Encoding utf8
    [IO.Directory]::Move($stage, $out)
    Write-Host "Compile-only evidence: $out"
} finally { $env:PATH = $priorPath; Pop-Location }
