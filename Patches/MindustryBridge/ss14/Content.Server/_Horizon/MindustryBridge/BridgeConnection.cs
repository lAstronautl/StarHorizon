using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// One TCP connection to the Mindustry <c>horizon-bridge</c> mod, speaking the line-delimited JSON protocol
/// in <c>CONTRACT.md</c>. Reading runs on a background task; every received line becomes a
/// <see cref="JsonObject"/> in <see cref="Inbox"/>, which the game thread drains. Sending is thread-safe.
/// The handshake (<c>hello</c>) is validated by <see cref="MindustryBridgeSystem"/>.
/// </summary>
public sealed class BridgeConnection : IDisposable
{
    public const string ProtocolName = "horizon-mindustry-bridge";
    public const int ProtocolVersion = 2;

    /// <summary>
    /// Longest line accepted, so a misbehaving peer can't make us buffer forever. A sprite file (base64) fits.
    /// </summary>
    private const int MaxLineLength = 4 * 1024 * 1024;

    public readonly ConcurrentQueue<JsonObject> Inbox = new();

    private readonly TcpClient _client = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _writeLock = new();
    private StreamWriter? _writer;

    /// <summary>
    /// The socket is connected (not necessarily handshaken).
    /// </summary>
    public volatile bool Open;

    /// <summary>
    /// The connection ended: refused, closed by the peer, malformed data or <see cref="Dispose"/>.
    /// </summary>
    public volatile bool Closed;

    public volatile string? CloseReason;

    public DateTime LastReceived = DateTime.UtcNow;

    public static BridgeConnection Start(string host, int port)
    {
        var conn = new BridgeConnection();
        _ = conn.RunAsync(host, port);
        return conn;
    }

    private async Task RunAsync(string host, int port)
    {
        try
        {
            await _client.ConnectAsync(host, port, _cts.Token);
            var stream = _client.GetStream();
            lock (_writeLock)
            {
                _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            }

            Open = true;
            LastReceived = DateTime.UtcNow;

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var line = new StringBuilder();
            var buffer = new char[4096];
            while (!_cts.IsCancellationRequested)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), _cts.Token);
                if (read == 0)
                {
                    Close("closed by peer");
                    return;
                }

                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != '\n')
                    {
                        line.Append(buffer[i]);
                        if (line.Length > MaxLineLength)
                        {
                            Close("line too long");
                            return;
                        }

                        continue;
                    }

                    var text = line.ToString().TrimEnd('\r');
                    line.Clear();
                    if (text.Length == 0)
                        continue;

                    if (JsonNode.Parse(text) is not JsonObject obj)
                    {
                        Close("not a JSON object");
                        return;
                    }

                    LastReceived = DateTime.UtcNow;
                    Inbox.Enqueue(obj);
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException
                                      or ObjectDisposedException or System.Text.Json.JsonException)
        {
            Close(e.Message);
        }
    }

    public bool Send(JsonObject message)
    {
        lock (_writeLock)
        {
            if (_writer == null || Closed)
                return false;

            try
            {
                _writer.Write(message.ToJsonString());
                _writer.Write('\n');
                return true;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
            {
                Close(e.Message);
                return false;
            }
        }
    }

    public void Close(string reason)
    {
        if (Closed)
            return;

        CloseReason = reason;
        Closed = true;
        Open = false;
        _cts.Cancel();
        try
        {
            _client.Close();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        Close("disposed");
        _cts.Dispose();
    }
}
