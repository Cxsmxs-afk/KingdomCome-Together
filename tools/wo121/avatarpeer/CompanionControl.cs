// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Globalization;
using System.Text;

internal sealed class CompanionControl
{
    private sealed record Point(float X, float Y, float Z, long Stamp, long Segment);
    private volatile Point? host;
    private Point? target;
    private long hostSegment, commandSegment;
    private readonly StringBuilder line = new();
    private bool overflow, follow;
    private double issued;
    private string? reported;
    public bool Leaving { get; private set; }
    public string Status { get; private set; } = "hold";

    // One relay reader publishes immutable observations. Preserve a gap even when
    // a new sample arrives before the movement loop has observed the stale one.
    public void Observe(float x, float y, float z, bool stale)
    {
        if (stale || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            host = null;
            return;
        }
        long stamp = Stopwatch.GetTimestamp();
        var previous = host;
        if (previous == null || Stopwatch.GetElapsedTime(previous.Stamp, stamp).TotalSeconds > 3) hostSegment++;
        host = new(x, y, z, stamp, hostSegment);
    }

    private readonly byte[] logBuffer = new byte[4096];
    private readonly StringBuilder logLine = new();
    private string drop = "", bind = "";
    private uint entity;

    // AwaitBind leaves this same stream immediately after the matching newline.
    public void VerifyBinding(FileStream log)
    {
        long unread = log.Length - log.Position;
        if (unread < 0 || unread > 65536) throw new IOException("Companion binding log discontinuity.");
        while (unread > 0)
        {
            int n = log.Read(logBuffer, 0, (int)Math.Min(unread, logBuffer.Length));
            if (n == 0) throw new IOException("Companion binding log truncated.");
            unread -= n;
            for (int i = 0; i < n; i++)
            {
                if (logBuffer[i] != 10)
                {
                    if (logLine.Length >= 8192) throw new IOException("Companion binding log line too long.");
                    logLine.Append((char)logBuffer[i]);
                    continue;
                }
                string row = logLine.ToString();
                logLine.Clear();
                bool lost = row.Contains(drop, StringComparison.Ordinal) ||
                    row.Contains("MP-NPCWRITE DISARMED", StringComparison.Ordinal);
                if (row.Contains(bind, StringComparison.Ordinal))
                {
                    var id = System.Text.RegularExpressions.Regex.Match(row, @"\beid=0x([0-9A-Fa-f]{1,8})\b");
                    lost |= !id.Success || !uint.TryParse(id.Groups[1].Value, NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out uint next) || next != entity;
                }
                if (lost)
                {
                    Console.WriteLine("BOT-T4 binding=retired reason=native-drop-or-rebind");
                    throw new IOException("Companion proxy retired.");
                }
            }
        }
    }

    public void Begin(byte peer, uint boundEntity)
    {
        entity = boundEntity;
        drop = $"MP-NPCWRITE npc=kcd2mp_{peer} event=drop ";
        bind = $"MP-NPCBIND npc=kcd2mp_{peer} result=ok";
        for (int i = 0; i < 256 && Console.KeyAvailable; i++) Console.ReadKey(true);
        if (Console.KeyAvailable) throw new IOException("Companion terminal backlog.");
        Console.WriteLine("Companion ready. Type follow, here, goto X Y Z, halt or leave and press Enter.");
    }

    private void Stop(string reason)
    {
        target = null;
        follow = false;
        Status = reason;
    }

    public void Dispatch(string input, double now)
    {
        var current = FreshHost();
        string[] parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Stop("hold");
        switch (parts)
        {
            case ["halt"]: break;
            case ["leave"]: Leaving = true; Status = "leave"; break;
            case ["follow"] when current != null: follow = true; break;
            case ["here"] when current != null: target = current; break;
            case ["goto", var a, var b, var c] when current != null && Number(a, out float x) && Number(b, out float y) && Number(c, out float z):
                target = new(x, y, z, 0, current.Segment); break;
            default: Status = "invalid-command-or-stale-host"; break;
        }
        commandSegment = current?.Segment ?? 0;
        issued = now;
        Console.WriteLine($"BOT-T4 command=received mode={(follow ? "follow" : target != null ? "point" : Status)}");
    }

    private static bool Number(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private Point? FreshHost()
    {
        var point = host;
        return point != null && Stopwatch.GetElapsedTime(point.Stamp).TotalSeconds <= 3 ? point : null;
    }

    public void PollConsole(double now)
    {
        for (int i = 0; i < 96 && Console.KeyAvailable && !Leaving; i++)
        {
            var key = Console.ReadKey(true);
            if (key.KeyChar is (char)4 or (char)26)
            {
                Dispatch("leave", now);
                break;
            }
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                Dispatch(overflow ? "" : line.ToString().Trim(), now);
                line.Clear();
                overflow = false;
            }
            else if (key.Key == ConsoleKey.Backspace && line.Length > 0)
            {
                line.Length--;
                Console.Write("\b \b");
            }
            else if (!char.IsControl(key.KeyChar))
            {
                if (line.Length == 80) overflow = true;
                else { line.Append(key.KeyChar); Console.Write(key.KeyChar); }
            }
        }
    }

    public bool Advance(ref float x, ref float y, float z, ref float yaw, out float speed, double dt, double now)
    {
        var current = FreshHost();
        speed = 0;
        if (now >= VisibleAction.EndSeconds(VisibleAction.Companion) - 0.25) { Leaving = true; Stop("timeout"); }
        var goal = follow ? current : target;
        if ((follow || target != null) && (current == null || current.Segment != commandSegment)) Stop("stale-host");
        else if (goal != null && current != null &&
            (MathF.Abs(current.Z - z) > 0.5f || MathF.Sqrt(MathF.Pow(current.X - x, 2) + MathF.Pow(current.Y - y, 2)) > 20))
            Stop("host-outside-training-area");
        else if (goal != null)
        {
            float dx = goal.X - x, dy = goal.Y - y;
            float distance = MathF.Sqrt(dx * dx + dy * dy);
            float remaining = distance - (follow ? 2f : 0.25f);
            if (distance > 20 || MathF.Abs(goal.Z - z) > 0.5f) Stop("outside-training-area");
            else if (now - issued > 30) Stop("command-expired");
            else if (remaining <= 0.001f)
            {
                if (follow) Status = "follow-hold";
                else Stop("point-reached-in-sent-pose");
            }
            else
            {
                float step = Math.Min(remaining, (float)Math.Clamp(dt, 0, 0.1));
                x += dx / distance * step;
                y += dy / distance * step;
                yaw = MathF.Atan2(-dx, dy);
                speed = 1;
                Status = follow ? "follow" : "walk-to-point";
            }
        }
        bool edge = reported != Status;
        reported = Status;
        return edge;
    }
}
