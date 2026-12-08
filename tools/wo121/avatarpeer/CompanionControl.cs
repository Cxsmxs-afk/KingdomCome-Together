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

    internal enum Outcome { Accepted, Rejected, Halted, Expired }
    internal readonly record struct Receipt(long Sequence, Outcome Result, string Reason);
    private long sequence;

    private static bool Outside(Point p, float x, float y, float z) =>
        MathF.Abs(p.Z - z) > 0.5f || (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y) > 400;

    public Receipt Dispatch(string input, double now, float x, float y, float z)
    {
        sequence++;
        Stop("hold");
        string[] parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (Leaving || now >= VisibleAction.EndSeconds(VisibleAction.Companion) - 0.25)
            return new(sequence, Outcome.Rejected, "session-ending");
        if (parts is ["halt"]) return new(sequence, Outcome.Halted, "halt");
        if (parts is ["leave"]) { Leaving = true; Status = "leave"; return new(sequence, Outcome.Accepted, "leave"); }
        var current = FreshHost();
        Point? point = null;
        if (parts is ["goto", var a, var b, var c])
        {
            if (!Number(a, out float gx) || !Number(b, out float gy) || !Number(c, out float gz))
                return new(sequence, Outcome.Rejected, "invalid-coordinate");
            point = new(gx, gy, gz, 0, 0);
        }
        else if (parts is not (["follow"] or ["here"]))
            return new(sequence, Outcome.Rejected, "invalid-command");
        if (current == null) return new(sequence, Outcome.Rejected, "stale-host");
        if (Outside(current, x, y, z)) return new(sequence, Outcome.Rejected, "host-outside-training-area");
        if (point != null && Outside(point, x, y, z)) return new(sequence, Outcome.Rejected, "outside-training-area");
        follow = parts[0] == "follow";
        target = follow ? null : point ?? current;
        commandSegment = current.Segment;
        issued = now;
        return new(sequence, Outcome.Accepted, parts[0]);
    }

    private static bool Number(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private Point? FreshHost()
    {
        var point = host;
        return point != null && Stopwatch.GetElapsedTime(point.Stamp).TotalSeconds <= 3 ? point : null;
    }

    public void PollConsole(double now, float x, float y, float z, Action<Receipt> report)
    {
        for (int i = 0; i < 96 && Console.KeyAvailable && !Leaving; i++)
        {
            var key = Console.ReadKey(true);
            if (key.KeyChar is (char)4 or (char)26)
            {
                report(Dispatch("leave", now, x, y, z));
                break;
            }
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                report(Dispatch(overflow ? "" : line.ToString().Trim(), now, x, y, z));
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

    public bool Advance(ref float x, ref float y, float z, ref float yaw, out float speed, double dt, double now, out Receipt? ended)
    {
        var current = FreshHost();
        bool hadCommand = follow || target != null;
        ended = null;
        speed = 0;
        if (now >= VisibleAction.EndSeconds(VisibleAction.Companion) - 0.25) { Leaving = true; Stop("timeout"); }
        var goal = follow ? current : target;
        if ((follow || target != null) && (current == null || current.Segment != commandSegment)) Stop("stale-host");
        else if (goal != null && current != null &&
            Outside(current, x, y, z))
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
                else Stop("point-within-tolerance");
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
        if (hadCommand && !follow && target == null)
            ended = new(sequence, Status is "command-expired" or "timeout" ? Outcome.Expired : Outcome.Halted, Status);
        bool edge = reported != Status;
        reported = Status;
        return edge;
    }
}
