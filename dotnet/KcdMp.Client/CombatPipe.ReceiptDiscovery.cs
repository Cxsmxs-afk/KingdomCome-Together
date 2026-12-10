using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using KcdMp.Wire;

namespace KcdMp.Client;

public sealed partial class CombatPipe
{
    private readonly ReceiptProbeCache _receiptProbes = new();

    internal sealed class ReceiptProbeCache
    {
        private readonly ConditionalWeakTable<object, Lazy<Task<bool>>> _attempts = new();

        internal async Task<bool> CheckAsync(object stream, bool enabled, Func<bool> current, Func<Task<bool>> run)
        {
            if (!enabled || !current()) return false;
            var attempt = _attempts.GetValue(stream, _ => new Lazy<Task<bool>>(run));
            return await attempt.Value && current();
        }
    }
    internal static readonly bool ReceiptDiscoveryEnabled =
        Environment.GetEnvironmentVariable("KCDMP_TEST_RECEIPT_DISCOVERY") == "1";

    internal async Task<bool> ProbeReceiptStatusAsync()
    {
        if (!ReceiptDiscoveryEnabled || CaptureSource() is not { } source) return false;
        bool Current() => TrySourceSequence(source, out _);
        return await _receiptProbes.CheckAsync(source.Pipe, ReceiptDiscoveryEnabled, Current, async () =>
        {
            bool agreed = await CheckReceiptStatusAsync(Current, async (body, ct) =>
                (await SendAndAwaitAsync(Wo163, body, Wo163Reply, ct, exactSequence: true, requiredPipe: source.Pipe)).Body,
                ReplyDeadline);
            if (Current()) Console.WriteLine($"MP-RECEIPT discovery={(agreed ? "v2" : "unavailable")}");
            return agreed;
        });
    }

    internal static async Task<bool> CheckReceiptStatusAsync(Func<bool> current,
        Func<byte[], CancellationToken, Task<byte[]?>> exchange, TimeSpan budget)
    {
        const byte op = Protocol.Wo211OpStatus;
        using var timeout = new CancellationTokenSource(budget);
        try
        {
            if (!current()) return false;
            var ad = await exchange([op], timeout.Token).WaitAsync(timeout.Token);
            if (!current() || ad is not [1, _, op, 0, ..] ||
                !ad.AsSpan(4).StartsWith("w211 receipt_offer=2 w211 bits="u8)) return false;
            byte[] challenge = [op, .. "RCP?"u8, 2, .. RandomNumberGenerator.GetBytes(16)];
            var ack = await exchange(challenge, timeout.Token).WaitAsync(timeout.Token);
            if (!current() || timeout.IsCancellationRequested || !Matches(ack, (byte)'!')) return false;
            challenge[4] = (byte)'C';
            var accepted = await exchange(challenge, timeout.Token).WaitAsync(timeout.Token);
            return current() && !timeout.IsCancellationRequested && Matches(accepted, (byte)'A');

            bool Matches(byte[]? reply, byte stage) => reply is { Length: 25 } &&
                reply is [1, _, op, 0, (byte)'R', (byte)'C', (byte)'P', _, 2, ..] &&
                reply[7] == stage && reply.AsSpan(9).SequenceEqual(challenge.AsSpan(6));
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return false; }
    }
}
