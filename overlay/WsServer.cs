using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
    const int MaxPayload = 1 << 20;

    public event Action<string>? OnMessage;
    public event Action? OnDisconnect;

    public void Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                _ = Task.Run(() => Handle(client));
            }
        });
    }

    async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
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

                await ReadFrames(stream);
            }
            catch (IOException) { }
            catch (SocketException) { }
            finally { OnDisconnect?.Invoke(); }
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
        while (true)
        {
            await ReadExact(s, head, 2);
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
                case 0x1: OnMessage?.Invoke(Encoding.UTF8.GetString(data)); break;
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
