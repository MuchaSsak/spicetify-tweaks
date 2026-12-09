using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SubtitleOverlay;

/// <summary>
/// Tiny localhost-only WebSocket server. Accepts text messages from the Spotify extension
/// (Origin https://xpui.app.spotify.com) and hands them to <see cref="OnMessage"/>.
/// </summary>
sealed class WsServer
{
    public const int Port = 47823;
    const string AllowedOrigin = "https://xpui.app.spotify.com";
    const string Guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    const int MaxPayload = 16 << 20; // whole transcripts can be a few hundred KB

    public event Action<string>? OnMessage;
    /// <summary>Raised when the last connected Spotify page goes away (Spotify closed).</summary>
    public event Action? OnAllDisconnected;
    /// <summary>Raised when a Spotify page connects.</summary>
    public event Action? OnConnected;

    int connected;
    TcpListener? listener;
    readonly System.Collections.Generic.List<NetworkStream> clients = new();

    /// <summary>Send a text message to every connected Spotify page.</summary>
    public void Broadcast(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        byte[] head;
        if (data.Length < 126) head = new byte[] { 0x81, (byte)data.Length };
        else if (data.Length < 65536) head = new byte[] { 0x81, 126, (byte)(data.Length >> 8), (byte)data.Length };
        else
        {
            // whole transcripts (accurate version sent to the Spotify panel) can be a few hundred KB
            head = new byte[10];
            head[0] = 0x81; head[1] = 127;
            long len = data.Length;
            for (int i = 9; i >= 2; i--) { head[i] = (byte)len; len >>= 8; }
        }
        var frame = new byte[head.Length + data.Length];
        head.CopyTo(frame, 0);
        data.CopyTo(frame, head.Length);
        NetworkStream[] targets;
        lock (clients) targets = clients.ToArray();
        foreach (var s in targets)
        {
            try { lock (s) s.Write(frame); } catch { }
        }
    }

    public void Start()
    {
        listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync();
                    _ = Task.Run(() => Handle(client));
                }
                catch (ObjectDisposedException) { return; }
                catch { await Task.Delay(500); } // keep listening no matter what
            }
        });
    }

    async Task Handle(TcpClient client)
    {
        bool upgraded = false;
        NetworkStream? stream = null;
        using (client)
        {
            try
            {
                stream = client.GetStream();
                var request = await ReadHeaders(stream);
                if (request == null) return;

                string? key = null, origin = null;
                foreach (var line in request.Split("\r\n"))
                {
                    int i = line.IndexOf(':');
                    if (i <= 0) continue;
                    var name = line[..i].Trim().ToLowerInvariant();
                    var value = line[(i + 1)..].Trim();
                    if (name == "sec-websocket-key") key = value;
                    else if (name == "origin") origin = value;
                }
                if (key == null || !string.Equals(origin, AllowedOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    await Write(stream, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
                    return;
                }

                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + Guid)));
                await Write(stream,
                    "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
                upgraded = true;
                Interlocked.Increment(ref connected);
                lock (clients) clients.Add(stream);
                OnConnected?.Invoke();

                await ReadFrames(stream);
            }
            catch (Exception) { /* connection dropped or bad frame: just close it */ }
            finally
            {
                if (upgraded)
                {
                    lock (clients) clients.Remove(stream!);
                    if (Interlocked.Decrement(ref connected) == 0) OnAllDisconnected?.Invoke();
                }
            }
        }
    }

    static async Task<string?> ReadHeaders(NetworkStream s)
    {
        var buf = new byte[8192];
        int len = 0;
        while (len < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(len, buf.Length - len));
            if (n == 0) return null;
            len += n;
            var text = Encoding.ASCII.GetString(buf, 0, len);
            if (text.Contains("\r\n\r\n")) return text;
        }
        return null;
    }

    async Task ReadFrames(NetworkStream s)
    {
        var head = new byte[14];
        var message = new MemoryStream(); // big messages arrive split into continuation frames
        while (true)
        {
            await ReadExact(s, head, 2);
            bool fin = (head[0] & 0x80) != 0;
            int opcode = head[0] & 0x0F;
            bool masked = (head[1] & 0x80) != 0;
            long len = head[1] & 0x7F;
            if (len == 126) { await ReadExact(s, head, 2); len = (head[0] << 8) | head[1]; }
            else if (len == 127)
            {
                await ReadExact(s, head, 8);
                len = 0;
                for (int i = 0; i < 8; i++) len = (len << 8) | head[i];
            }
            if (len > MaxPayload) return;

            var mask = new byte[4];
            if (masked) await ReadExact(s, mask, 4);
            var data = new byte[len];
            await ReadExact(s, data, (int)len);
            if (masked) for (int i = 0; i < data.Length; i++) data[i] ^= mask[i % 4];

            switch (opcode)
            {
                case 0x1: // text (first or only frame)
                case 0x0: // continuation
                    if (opcode == 0x1) message.SetLength(0);
                    message.Write(data);
                    if (message.Length > MaxPayload) return;
                    if (fin)
                    {
                        OnMessage?.Invoke(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                        message.SetLength(0);
                    }
                    break;
                case 0x8: return; // close
                case 0x9: // ping -> pong
                    var pong = new byte[2 + data.Length];
                    pong[0] = 0x8A; pong[1] = (byte)data.Length;
                    data.CopyTo(pong, 2);
                    await s.WriteAsync(pong);
                    break;
            }
        }
    }

    static async Task ReadExact(NetworkStream s, byte[] buf, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(read, count - read));
            if (n == 0) throw new IOException("closed");
            read += n;
        }
    }

    static Task Write(NetworkStream s, string text) => s.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();
}
