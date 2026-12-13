using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace CloudLitePlayer.Services;

internal static partial class SourceHttp
{
    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = ConnectAsync
    }) { Timeout = TimeSpan.FromSeconds(12) };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host;
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("仅支持公网音源");
        foreach (var address in addresses)
        {
            ct.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("无法连接音源");
    }

    public static bool TryUri(string? value, out Uri uri, bool allowHttp = false)
    {
        uri = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttps && (!allowHttp || parsed.Scheme != Uri.UriSchemeHttp)) ||
            !parsed.IsDefaultPort || parsed.UserInfo.Length != 0 ||
            parsed.HostNameType != UriHostNameType.Dns || !parsed.IdnHost.Contains('.') ||
            value!.Any(char.IsControl)) return false;
        uri = parsed;
        return true;
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, CancellationToken ct,
        string method = "GET", string? body = null, IReadOnlyDictionary<string, string>? headers = null,
        long? rangeStart = null, Func<string, bool>? acceptsUrl = null, string contentType = "application/json",
        Func<Uri, bool>? upgradeRedirect = null, bool allowHttp = false, bool lxRequest = false, long? rangeEnd = null)
    {
        if (!TryUri(url, out var uri, allowHttp) || acceptsUrl?.Invoke(url) == false)
            throw new InvalidDataException(allowHttp ? "音源地址必须是有效的 HTTP 或 HTTPS 地址" : "音源地址必须是有效的 HTTPS 地址");
        string verb = method.ToUpperInvariant();
        if (verb is not ("GET" or "POST" or "HEAD")) throw new InvalidDataException("不支持该请求方法");
        if (body?.Length > ScriptHost.MaxSourceBytes) throw new InvalidDataException("请求内容过大");
        for (int hop = 0; hop <= 4; hop++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(verb), uri);
            if (verb == "POST" && body != null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
            if (rangeStart.HasValue)
            {
                request.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }
            if (headers != null)
                foreach (var (key, value) in headers)
                    if (IsMediaHeader(key, value) || lxRequest && IsLxHeader(key, value))
                        request.Headers.TryAddWithoutValidation(key, value);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            var status = response.StatusCode;
            response.Dispose();
            if (location == null || !Uri.TryCreate(uri, location, out var next))
                break;
            if (next.Scheme == Uri.UriSchemeHttp && next.IsDefaultPort && upgradeRedirect?.Invoke(next) == true)
                next = new UriBuilder(next) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
            if (!TryUri(next.AbsoluteUri, out _, allowHttp) || acceptsUrl?.Invoke(next.AbsoluteUri) == false)
                break;
            if (status == HttpStatusCode.SeeOther || ((int)status is 301 or 302 && verb == "POST"))
                verb = "GET";
            // Only vetted CDN redirects retain playback headers. Script request headers stay on the original host.
            if (next.Host != uri.Host || uri.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
            {
                if (acceptsUrl == null || lxRequest) headers = null;
                if (verb == "POST") break;
            }
            uri = next;
        }
        throw new HttpRequestException("重定向地址无效");
    }

    public static bool IsMediaHeader(string name, string value) =>
        value.Length is > 0 and <= 1024 && value.All(c => c is >= ' ' and <= '~') &&
        (name.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("Accept", StringComparison.OrdinalIgnoreCase));

    private static bool IsLxHeader(string name, string value) =>
        value.Length <= 4096 && value.All(c => c is >= ' ' and <= '~') &&
        (name.StartsWith("X-", StringComparison.OrdinalIgnoreCase) || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase));

    public static async Task<string> ReadTextAsync(HttpContent content, int limit, CancellationToken ct)
        => Encoding.UTF8.GetString(await ReadBytesAsync(content, limit, ct));

    public static async Task<byte[]> ReadBytesAsync(HttpContent content, int limit, CancellationToken ct)
    {
        using var destination = new MemoryStream();
        await CopyAsync(content, destination, limit, ct);
        return destination.ToArray();
    }

    public static async Task CopyAsync(HttpContent content, Stream output, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength > limit) throw new InvalidDataException("音源响应超出大小限制");
        await using var input = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[64 * 1024];
        int remaining = limit;
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) != 0)
        {
            remaining -= count;
            if (remaining < 0) throw new InvalidDataException("音源响应超出大小限制");
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // Special-use ranges: unspecified, RFC1918, CGNAT, loopback, link-local, documentation,
            // benchmarking, multicast and reserved. Be conservative about future special assignments.
            return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224 &&
                !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                !(bytes[0] == 169 && bytes[1] == 254) &&
                !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && (bytes[1] == 0 || bytes[1] == 168 || (bytes[1] == 88 && bytes[2] == 99))) &&
                !(bytes[0] == 198 && (bytes[1] is 18 or 19 || (bytes[1] == 51 && bytes[2] == 100))) &&
                !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
        }
        // Only global unicast; exclude IETF special assignments, documentation, 6to4 and scoped addresses.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
            (bytes[0] & 0xe0) == 0x20 &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] < 0x02) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
            !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }
}
