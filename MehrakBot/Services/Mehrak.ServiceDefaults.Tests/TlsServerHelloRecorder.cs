using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Mehrak.ServiceDefaults.Tests;

/// <summary>
/// A byte-for-byte loopback forwarder that records the server's TLS handshake
/// flight and extracts the key_share group and PSK selection from the ServerHello. It is only a
/// wire observer, so the client and server still speak directly to each other's TLS stacks.
/// </summary>
internal sealed class TlsServerHelloRecorder : IAsyncDisposable
{
    public const ushort X25519MlKem768 = 0x11EC;

    private readonly TcpListener m_Listener;
    private readonly CancellationTokenSource m_Cancellation = new();
    private readonly TaskCompletionSource<(ushort Group, bool Resumed)> m_ServerHello =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MemoryStream m_ServerFlight = new();
    private readonly Task m_Pump;

    internal TlsServerHelloRecorder(int upstreamPort)
    {
        m_Listener = new TcpListener(IPAddress.Loopback, 0);
        m_Listener.Start();
        Port = ((IPEndPoint)m_Listener.LocalEndpoint).Port;
        UpstreamPort = upstreamPort;
        m_Pump = PumpAsync();
    }

    public int Port { get; }

    private int UpstreamPort { get; }

    public Task<(ushort Group, bool Resumed)> ServerHello => m_ServerHello.Task;

    public async ValueTask DisposeAsync()
    {
        await m_Cancellation.CancelAsync();
        m_Listener.Stop();

        try
        {
            await m_Pump.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or SocketException)
        {
            // The connection is torn down by the test; shutdown errors are not interesting.
        }

        m_Cancellation.Dispose();
        m_ServerFlight.Dispose();
    }

    private async Task PumpAsync()
    {
        try
        {
            using var client = await m_Listener.AcceptTcpClientAsync(m_Cancellation.Token);
            using var upstream = new TcpClient();
            await upstream.ConnectAsync(IPAddress.Loopback, UpstreamPort, m_Cancellation.Token);

            var clientToServer = PumpOneWayAsync(
                client.GetStream(), upstream.GetStream(), m_Cancellation.Token, onData: null);
            var serverToClient = PumpOneWayAsync(
                upstream.GetStream(), client.GetStream(), m_Cancellation.Token, OnServerData);
            await Task.WhenAll(clientToServer, serverToClient);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // Expected when the test ends or the handshake fails.
        }
    }

    private async Task PumpOneWayAsync(
        NetworkStream source,
        NetworkStream destination,
        CancellationToken cancellationToken,
        Func<ReadOnlyMemory<byte>, ValueTask>? onData)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int read;
            try
            {
                read = await source.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return;
            }

            if (read == 0)
                return;

            if (onData is not null)
                await onData(buffer.AsMemory(0, read));

            try
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await destination.FlushAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private ValueTask OnServerData(ReadOnlyMemory<byte> data)
    {
        lock (m_ServerFlight)
        {
            if (m_ServerHello.Task.IsCompleted)
                return ValueTask.CompletedTask;

            m_ServerFlight.Write(data.Span);
            if (TryReadServerHello(m_ServerFlight.GetBuffer().AsSpan(0, (int)m_ServerFlight.Length), out var hello))
                m_ServerHello.TrySetResult(hello);
        }

        return ValueTask.CompletedTask;
    }

    private static bool TryReadServerHello(ReadOnlySpan<byte> flight, out (ushort Group, bool Resumed) hello)
    {
        hello = default;
        var handshake = new List<byte>(capacity: 512);
        var offset = 0;
        while (offset + 5 <= flight.Length)
        {
            var recordType = flight[offset];
            var recordLength = BinaryPrimitives.ReadUInt16BigEndian(flight[(offset + 3)..]);
            if (offset + 5 + recordLength > flight.Length)
                return false;

            if (recordType == 22)
                handshake.AddRange(flight.Slice(offset + 5, recordLength).ToArray());

            offset += 5 + recordLength;

            var handshakeOffset = 0;
            while (handshakeOffset + 4 <= handshake.Count)
            {
                var messageType = handshake[handshakeOffset];
                var messageLength = (handshake[handshakeOffset + 1] << 16) |
                                    (handshake[handshakeOffset + 2] << 8) |
                                    handshake[handshakeOffset + 3];
                if (handshakeOffset + 4 + messageLength > handshake.Count)
                    break;

                if (messageType == 2)
                {
                    var body = handshake.GetRange(handshakeOffset + 4, messageLength).ToArray();
                    return TryReadExtensions(body, out hello);
                }

                handshakeOffset += 4 + messageLength;
            }
        }

        return false;
    }

    private static bool TryReadExtensions(ReadOnlySpan<byte> body, out (ushort Group, bool Resumed) hello)
    {
        hello = default;
        var offset = 2 + 32; // legacy_version + random
        if (offset >= body.Length)
            return false;

        offset += 1 + body[offset]; // session_id
        offset += 2 + 1; // cipher_suite + compression_method
        if (offset + 2 > body.Length)
            return false;

        var extensionsLength = BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
        offset += 2;
        if (offset + extensionsLength > body.Length)
            return false;

        var end = offset + extensionsLength;
        while (offset + 4 <= end)
        {
            var extensionType = BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
            var extensionLength = BinaryPrimitives.ReadUInt16BigEndian(body[(offset + 2)..]);
            offset += 4;
            if (offset + extensionLength > end)
                return false;

            if (extensionType == 51 && extensionLength >= 2) // key_share
                hello.Group = BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
            if (extensionType == 41 && extensionLength == 2) // pre_shared_key: selected ticket identity
                hello.Resumed = true;

            offset += extensionLength;
        }

        return offset == end;
    }
}
