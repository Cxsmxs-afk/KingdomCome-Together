# Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
# GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
# content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
# Hash the decompressed startup entry. PAK container hashes also cover timestamps.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-PakStartupSource($Stream, [string]$ExpectedHash, [string]$Label) {
    $archive = [IO.Compression.ZipArchive]::new($Stream, [IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        $name = 'Scripts/Startup/kdcmp.lua'
        $entries = @($archive.Entries | Where-Object { $_.FullName.Replace('\', '/') -ieq $name })
        if ($entries.Count -ne 1) { throw "Expected one $name in $Label, found $($entries.Count)." }
        $lua = $entries[0].Open()
        try { $actual = (Get-FileHash -InputStream $lua -Algorithm SHA256).Hash }
        finally { $lua.Dispose() }
        if ($actual -ne $ExpectedHash) { throw "Startup Lua mismatch in $Label (expected $ExpectedHash, got $actual)." }
    }
    finally { $archive.Dispose() }
}

function Assert-PakFileStartupSource([string]$Path, [string]$ExpectedHash) {
    $stream = [IO.File]::OpenRead($Path)
    try { Assert-PakStartupSource $stream $ExpectedHash $Path }
    finally { $stream.Dispose() }
}

function Get-BuildStartupHash([string]$RepoRoot) {
    (Get-FileHash -LiteralPath (Join-Path $RepoRoot 'kdcmp/Data/Scripts/Startup/kdcmp.lua') -Algorithm SHA256).Hash
}
