using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace JeekPhoto.Core.Security;

/// <summary>
/// Single-port Kestrel connection middleware that auto-detects an optional HAProxy PROXY protocol v2
/// header on loopback connections (such as local frp).
/// Non-loopback connections never consume PROXY headers so remote clients cannot spoof RemoteEndPoint.
/// Direct TLS connections begin with 0x16 (not 0x0D) and pass through immediately with zero bytes consumed.
/// </summary>
public static class ProxyProtocolV2
{
    public const string ProxiedItemKey = "JeekPhoto.ProxyProtocolV2";
    internal static readonly byte[] Signature = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];
    private const int MaxPayloadBytes = 536;

    public static bool IsProxied(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(ProxiedItemKey, out var flag) == true
        && flag is true;

    internal static bool IsLoopback(EndPoint? endPoint)
    {
        if (endPoint is not IPEndPoint { Address: var ip })
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        return IPAddress.IsLoopback(ip);
    }

    public static async Task HandleConnectionAsync(ConnectionContext context, ConnectionDelegate next)
    {
        if (!IsLoopback(context.RemoteEndPoint))
        {
            await next(context);
            return;
        }

        var status = await TryConsumeHeaderAsync(context);
        if (status == ParseStatus.Invalid)
        {
            context.Abort(new ConnectionAbortedException("Invalid PROXY protocol v2 header."));
            return;
        }

        await next(context);
    }

    internal enum ParseStatus
    {
        NotProxy,
        Parsed,
        Invalid,
        NeedMoreData,
    }

    private static async Task<ParseStatus> TryConsumeHeaderAsync(ConnectionContext context)
    {
        var input = context.Transport.Input;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.ConnectionClosed, timeout.Token);

        while (true)
        {
            ReadResult result;
            try
            {
                result = await input.ReadAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                return ParseStatus.Invalid;
            }

            var buffer = result.Buffer;

            if (buffer.IsEmpty)
            {
                input.AdvanceTo(buffer.Start);
                if (result.IsCompleted)
                    return ParseStatus.NotProxy;
                continue;
            }

            var status = TryParse(buffer, out var consumed, out var clientIp, out var clientPort);
            switch (status)
            {
                case ParseStatus.NotProxy:
                    input.AdvanceTo(buffer.Start);
                    return ParseStatus.NotProxy;
                case ParseStatus.Parsed:
                    input.AdvanceTo(consumed);
                    context.Items[ProxiedItemKey] = true;
                    if (clientIp is not null)
                        context.RemoteEndPoint = new IPEndPoint(clientIp, clientPort);
                    return ParseStatus.Parsed;
                case ParseStatus.Invalid:
                    input.AdvanceTo(buffer.Start);
                    return ParseStatus.Invalid;
                case ParseStatus.NeedMoreData:
                    if (result.IsCompleted)
                    {
                        input.AdvanceTo(buffer.Start);
                        return ParseStatus.NotProxy;
                    }
                    input.AdvanceTo(buffer.Start, buffer.End);
                    break;
            }
        }
    }

    internal static ParseStatus TryParse(
        ReadOnlySequence<byte> buffer,
        out SequencePosition consumed,
        out IPAddress? clientIp,
        out int clientPort)
    {
        consumed = buffer.Start;
        clientIp = null;
        clientPort = 0;

        var prefixLen = (int)Math.Min(buffer.Length, Signature.Length);
        Span<byte> prefix = stackalloc byte[Signature.Length];
        buffer.Slice(0, prefixLen).CopyTo(prefix);
        if (!prefix[..prefixLen].SequenceEqual(Signature.AsSpan(0, prefixLen)))
            return ParseStatus.NotProxy;

        if (buffer.Length < Signature.Length + 4)
            return ParseStatus.NeedMoreData;

        Span<byte> fixedHeader = stackalloc byte[4];
        buffer.Slice(Signature.Length, 4).CopyTo(fixedHeader);
        var verCmd = fixedHeader[0];
        var famProto = fixedHeader[1];
        var payloadLen = BinaryPrimitives.ReadUInt16BigEndian(fixedHeader[2..4]);

        if ((verCmd & 0xF0) != 0x20 || payloadLen > MaxPayloadBytes)
            return ParseStatus.Invalid;

        var cmd = verCmd & 0x0F;
        if (cmd is not (0x00 or 0x01))
            return ParseStatus.Invalid;

        var totalLen = Signature.Length + 4 + payloadLen;
        if (buffer.Length < totalLen)
            return ParseStatus.NeedMoreData;

        if (cmd == 0x01) // PROXY
        {
            Span<byte> payload = payloadLen <= 536 ? stackalloc byte[payloadLen] : new byte[payloadLen];
            buffer.Slice(Signature.Length + 4, payloadLen).CopyTo(payload);

            var family = famProto & 0xF0;
            if (family == 0x10) // AF_INET
            {
                if (payloadLen < 12) return ParseStatus.Invalid;
                clientIp = new IPAddress(payload[..4]);
                clientPort = BinaryPrimitives.ReadUInt16BigEndian(payload[8..10]);
            }
            else if (family == 0x20) // AF_INET6
            {
                if (payloadLen < 36) return ParseStatus.Invalid;
                var ip = new IPAddress(payload[..16]);
                clientIp = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                clientPort = BinaryPrimitives.ReadUInt16BigEndian(payload[32..34]);
            }
        }

        consumed = buffer.GetPosition(totalLen);
        return ParseStatus.Parsed;
    }

    internal static byte[] BuildHeader(IPAddress sourceIp, ushort sourcePort, IPAddress destIp, ushort destPort)
    {
        if (sourceIp.IsIPv4MappedToIPv6) sourceIp = sourceIp.MapToIPv4();
        if (destIp.IsIPv4MappedToIPv6) destIp = destIp.MapToIPv4();

        if (sourceIp.AddressFamily == AddressFamily.InterNetwork && destIp.AddressFamily == AddressFamily.InterNetwork)
        {
            var buf = new byte[Signature.Length + 4 + 12];
            Signature.CopyTo(buf, 0);
            buf[12] = 0x21;
            buf[13] = 0x11;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), 12);
            sourceIp.TryWriteBytes(buf.AsSpan(16, 4), out _);
            destIp.TryWriteBytes(buf.AsSpan(20, 4), out _);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), sourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), destPort);
            return buf;
        }

        var src6 = sourceIp.AddressFamily == AddressFamily.InterNetworkV6 ? sourceIp : sourceIp.MapToIPv6();
        var dst6 = destIp.AddressFamily == AddressFamily.InterNetworkV6 ? destIp : destIp.MapToIPv6();
        var buf6 = new byte[Signature.Length + 4 + 36];
        Signature.CopyTo(buf6, 0);
        buf6[12] = 0x21;
        buf6[13] = 0x21;
        BinaryPrimitives.WriteUInt16BigEndian(buf6.AsSpan(14, 2), 36);
        src6.TryWriteBytes(buf6.AsSpan(16, 16), out _);
        dst6.TryWriteBytes(buf6.AsSpan(32, 16), out _);
        BinaryPrimitives.WriteUInt16BigEndian(buf6.AsSpan(48, 2), sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(buf6.AsSpan(50, 2), destPort);
        return buf6;
    }
}
