// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using KcdMp.Client;
using Xunit;

public class ManualWriteSequenceTests
{
    private const string Writing = "Writing 4602382 bytes to file '%USER%/saves/playline4/save043.whs'...";
    private const string End = "Sending E_MMI_SaveGameRequestEnd for savegame type ManualSave, questNameOverride: '";
    private const string Success = "Saving process ended with result: success.";
    private const string Disk = "[SAVE GAME] Binary saveload: After writing, result: SUCCESS   filesize/uncompressed: 1444483/4603462";
    [Theory]
    [InlineData("save042.whs", "save043.whs")]
    [InlineData("save043.whs", "save042.whs")]
    public void Two_complete_unmarked_manual_writes_do_not_prove_the_join_origin(string first, string second)
    {
        var observer = new ManualWriteSequence(Guid.NewGuid());
        foreach (var file in new[] { first, second })
        {
            Assert.Null(observer.Read(Writing.Replace("save043.whs", file)));
            Assert.Null(observer.Read(End + "'"));
            Assert.Null(observer.Read(Success));
            Assert.Null(observer.Read(Disk));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_marked_complete_sequence_returns_file(bool foreignFirst)
    {
        var nonce = Guid.NewGuid();
        var sequence = new ManualWriteSequence(nonce);
        string[] Chain(string marker) => [Writing, End + marker + "'", Success, Disk];
        var marked = Chain("kct_jms_" + nonce.ToString("N"));
        var foreign = Chain("");
        var rows = foreignFirst ? foreign.Concat(marked) : marked.Concat(foreign);
        Assert.Null(sequence.Read("SaveGame: '%USER%/saves/playline4/save043.whs' done."));
        var evidence = Assert.Single(rows.Select(row => sequence.Read(row)).Where(x => x != null));
        Assert.Equal(1444483, evidence!.Size);
        Assert.EndsWith("playline4/save043.whs", evidence.Path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Overlap_or_missing_process_success_cannot_finish(bool overlap)
    {
        var nonce = Guid.NewGuid();
        var sequence = new ManualWriteSequence(nonce);
        sequence.Read(Writing);
        if (overlap) sequence.Read(Writing);
        sequence.Read(End + "kct_jms_" + nonce.ToString("N") + "'");
        if (overlap) sequence.Read(Success);
        Assert.Null(sequence.Read(Disk));
    }
}
