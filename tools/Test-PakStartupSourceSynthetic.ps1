# Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
# GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
# content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PakStartupSource.ps1')

# Same version and length, different body; only the current bytes may pass.
$source = [Text.Encoding]::UTF8.GetBytes("version='1'`nreturn 2")
$stale = [Text.Encoding]::UTF8.GetBytes("version='1'`nreturn 1")
$inputStream = [IO.MemoryStream]::new($source)
try { $expected = (Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash }
finally { $inputStream.Dispose() }
foreach ($case in 'current', 'stale', 'missing', 'duplicate') {
    $pak = [IO.MemoryStream]::new()
    try {
        $archive = [IO.Compression.ZipArchive]::new($pak, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            $name = if ($case -eq 'missing') { 'Scripts/Other/kdcmp.lua' } else { 'Scripts/Startup/kdcmp.lua' }
            $entry = $archive.CreateEntry($name).Open()
            $bytes = if ($case -eq 'stale') { $stale } else { $source }
            try { $entry.Write($bytes, 0, $bytes.Length) } finally { $entry.Dispose() }
            if ($case -eq 'duplicate') { $null = $archive.CreateEntry('scripts/startup/kdcmp.lua') }
        }
        finally { $archive.Dispose() }
        $pak.Position = 0
        $failure = $null
        try { Assert-PakStartupSource $pak $expected $case }
        catch { $failure = $_.Exception.Message }
        if ($case -eq 'current' -and $failure) { throw $failure }
        if ($case -eq 'stale' -and $failure -notlike 'Startup Lua mismatch*') { throw "stale: $failure" }
        if ($case -in @('missing', 'duplicate') -and $failure -notlike 'Expected one*') { throw "${case}: $failure" }
    }
    finally { $pak.Dispose() }
}
