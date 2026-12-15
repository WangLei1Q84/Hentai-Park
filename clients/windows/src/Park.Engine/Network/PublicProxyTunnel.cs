using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Park.Core.Models;

namespace Park.Engine.Network;

// Only the user-configured proxy endpoint may be private. The CONNECT authority
// is a validated, fixed public IP; SocketsHttpHandler retains origin TLS/SNI.
internal static class PublicProxyTunnel
{
    internal static Uri Parse(string value)
    {
        var normalized = value.Contains("://", StringComparison.Ordinal) ? value : $"http://{value}";
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var proxy) ||
            proxy.Scheme is not ("http" or "https") || string.IsNullOrEmpty(proxy.Host) ||
            proxy.Port is < 1 or > 65535 || proxy.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(proxy.Query) || !string.IsNullOrEmpty(proxy.Fragment))
            throw new SourceError("CONFIG", "访问受限");
        _ = Authorization(proxy);
        return proxy;
    }

    private static string? Authorization(Uri proxy)
    {
        if (string.IsNullOrEmpty(proxy.UserInfo)) return null;
        var parts = proxy.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(parts[0]);
        var password = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        if (user.Length == 0 || user.Contains(':') || user.Concat(password).Any(char.IsControl))
            throw new SourceError("CONFIG", "访问受限");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
    }

    internal static async Task<Stream> ConnectAsync(Uri proxy, IPAddress address, int port, CancellationToken token)
    {
        if (!PublicAddressValidator.IsAllowedRemoteAddress(address, allowProxyFakeIp: false) || port != 443)
            throw new SourceError("BLOCKED", "访问受限");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        Stream? stream = null;
        try
        {
            await socket.ConnectAsync(proxy.DnsSafeHost, proxy.Port, token).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            if (proxy.Scheme == Uri.UriSchemeHttps)
            {
                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = proxy.IdnHost,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, token).ConfigureAwait(false);
            }

            var authority = new IPEndPoint(address, port).ToString();
            var request = $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n";
            if (Authorization(proxy) is { } auth) request += $"Proxy-Authorization: Basic {auth}\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request + "\r\n"), token).ConfigureAwait(false);

            // Do not read ahead into the origin's TLS stream.
            var reply = new byte[8192];
            var length = 0;
            while (length < reply.Length)
            {
                if (await stream.ReadAsync(reply.AsMemory(length, 1), token).ConfigureAwait(false) != 1)
                    throw new SourceError("NETWORK", "站点请求失败");
                length++;
                if (length < 4 || reply[length - 4] != 13 || reply[length - 3] != 10 ||
                    reply[length - 2] != 13 || reply[length - 1] != 10) continue;
                var lineEnd = Array.IndexOf(reply, (byte)13, 0, length);
                var columns = Encoding.ASCII.GetString(reply, 0, lineEnd).Split(' ');
                if (columns.Length < 2 || columns[0] is not ("HTTP/1.0" or "HTTP/1.1") || columns[1] != "200")
                    throw new SourceError("NETWORK", "站点请求失败");
                return stream;
            }
            throw new SourceError("NETWORK", "站点请求失败");
        }
        catch
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            else socket.Dispose();
            throw;
        }
    }
}
