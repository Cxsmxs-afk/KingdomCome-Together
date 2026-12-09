// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text.RegularExpressions;

namespace KcdMp.Client;

// One parser per admitted marked request. Only the log reader feeds it.
// Ambiguous evidence permanently closes the probe; closing never releases a save.
internal sealed class ManualWriteSequence(Guid nonce)
{
    internal sealed record Result(string Path, int Size);
    private const string Writing = "Writing ";
    private const string End = "Sending E_MMI_SaveGameRequestEnd";
    private const string Process = "Saving process ended with result:";
    private const string Disk = "Binary saveload: After writing, result:";
    private const string Prefix = "[SAVE GAME] ";
    private int _stage;
    private string? _path;
    private bool _match;
    private long _start;

    internal static bool Relevant(ReadOnlySpan<char> line)
    {
        if (line.StartsWith(Prefix)) line = line[Prefix.Length..];
        return line.StartsWith(Writing) || line.StartsWith(End) || line.StartsWith(Process) || line.StartsWith(Disk);
    }

    internal Result? Read(string raw)
    {
        if (_stage < 0) return null;
        var line = raw.TrimEnd('\r');
        if (line.StartsWith(Prefix, StringComparison.Ordinal)) line = line[Prefix.Length..];
        if (!Relevant(line)) return null;
        if (_stage > 0 && Environment.TickCount64 - _start > 30000) _stage = -1;
        if (_stage == 0 && line.StartsWith(Writing, StringComparison.Ordinal))
        {
            var m = Regex.Match(line, @"^Writing ([1-9][0-9]{0,9}) bytes to file '(%USER%/saves/playline[0-4]/[A-Za-z0-9_-]{1,96}\.whs)'\.\.\.$", RegexOptions.CultureInvariant);
            if (m.Success)
            {
                _path = m.Groups[2].Value;
                _start = Environment.TickCount64;
                _stage = 1;
                return null;
            }
        }
        else if (_stage == 1 && line.StartsWith(End + " for savegame type ", StringComparison.Ordinal))
        {
            _match = line == End + " for savegame type ManualSave, questNameOverride: 'kct_jms_" + nonce.ToString("N") + "'";
            _stage = 2;
            return null;
        }
        else if (_stage == 2 && line == Process + " success.")
        {
            _stage = 3;
            return null;
        }
        else if (_stage == 3)
        {
            var m = Regex.Match(line, @"^Binary saveload: After writing, result: SUCCESS +filesize/uncompressed: ([1-9][0-9]{0,9})/[1-9][0-9]{0,9}(?:\s|$)", RegexOptions.CultureInvariant);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int size))
            {
                _stage = _match ? -1 : 0;
                return _match ? new(_path!, size) : null;
            }
        }
        _stage = -1;
        return null;
    }
}
