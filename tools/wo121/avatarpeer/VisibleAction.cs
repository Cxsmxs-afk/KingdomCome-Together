// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

internal sealed class VisibleAction(bool training = false)
{
    public const int Duration = 15;
    public const string LongTraining = "solo-training-long";
    public const string Companion = "companion";
    public static bool IsTraining(string? scene) => scene is "solo-training" or LongTraining or Companion;
    public static int EndSeconds(string? scene) => scene == Companion ? 180 : Duration + (scene == LongTraining ? 180 : 0);

    public static int Lane(string? scene) => scene switch {
        "solo-training" or LongTraining or Companion or "visible-action-left" => -1, "visible-action-right" => 1, _ => 0
    };

    private double elapsed;
    private string? phase;
    public bool Cleared => phase == "clear";
    public (string Phase, float Offset, int Speed, bool Returning, bool Edge) Advance(double seconds)
    {
        elapsed = Math.Max(elapsed, seconds);
        var state = elapsed switch {
            < 2 => ("stand", 0f, 0, false),
            < 4 => ("walk-out", (float)(elapsed - 2), 1, false),
            < 5 => ("far-stand", 2f, 0, false),
            < 7 => ("walk-back", (float)(7 - elapsed), 1, true),
            < 8 => ("near-stand", 0f, 0, true),
            < 10 => ("attack", 0f, 0, false),
            < 13 when training => ("guard", 0f, 0, false),
            < 13 => ("crouch", 0f, 0, false),
            _ => ("clear", 0f, 0, false)
        };
        bool edge = phase != state.Item1;
        phase = state.Item1;
        return (phase, state.Item2, state.Item3, state.Item4, edge);
    }

    public static async Task<uint> AwaitBind(FileStream log, byte id, Func<Task> stand, Task reader, CancellationToken token, bool retainTail = false)
    {
        var match = new Regex($@"\bMP-NPCBIND npc=kcd2mp_{id} result=ok\b[^\r\n]*?\beid=0x(?<entity>[0-9a-fA-F]{{1,8}})\b");
        byte[] bytes = new byte[4096];
        var line = new StringBuilder();
        var watch = Stopwatch.StartNew();
        double nextPose = 0;
        bool overflow = false;
        while (watch.Elapsed.TotalSeconds < 20)
        {
            if (reader.IsCompleted) { await reader; throw new IOException("Host left during bind."); }
            if (watch.Elapsed.TotalSeconds >= nextPose) {
                await stand();
                nextPose = watch.Elapsed.TotalSeconds + 1;
            }
            int count = await log.ReadAsync(bytes, token);
            for (int i = 0; i < count; i++) {
                if (bytes[i] == 10) {
                    if (!overflow && match.Match(line.ToString()) is { Success: true } bind &&
                        uint.TryParse(bind.Groups["entity"].Value, System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out uint entity) && entity != 0)
                    {
                        if (retainTail) log.Seek(i + 1 - count, SeekOrigin.Current);
                        return entity;
                    }
                    line.Clear();
                    overflow = false;
                } else if (line.Length < 4096) line.Append((char)bytes[i]);
                else overflow = true;
            }
            await Task.Delay(50, token);
        }
        Console.WriteLine("BOT-T4 spawned=unconfirmed reason=native-bind-timeout");
        throw new IOException("Native proxy binding timed out.");
    }
}
