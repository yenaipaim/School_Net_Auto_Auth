using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public enum FakePortalMode
{
    RedirectSuccess,
    JsonSuccess,
    CredentialsRejected,
    DeviceLimit,

    /// <summary>WebCC 系两段式门户：登录后还要 GetInfo 取套餐、OpenNet 开网才算放行。</summary>
    WebCcPackage
}

public sealed record RecordedRequest(string Method, string Path, string? Body, string? Cookie);

/// <summary>
/// 测试用极简门户：TcpListener 手写 HTTP/1.1，避免 URL ACL 与本机端口占用问题。
/// 覆盖四种典型响应：302 + Cookie、JSON 成功、密码错、设备上限。
/// </summary>
public sealed class FakePortalServer : IAsyncDisposable
{
    private const string WarmupHtml = """
        <html><body>
        <form method="post" action="/portal/login">
          <input type="hidden" name="wlanuserip" value="10.20.30.40">
          <input type="hidden" name="nasip" value="10.0.0.9">
          <input type="text" name="userAccount">
          <input type="password" name="userPassword">
          <button type="submit">登录</button>
        </form>
        </body></html>
        """;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private readonly Task _loop;
    private readonly string _origin;
    private int _connections;
    private int _openNets;
    private int _reconnects;
    private int _released;

    public FakePortalServer()
    {
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _origin = $"http://127.0.0.1:{port}";
        _loop = Task.Run(AcceptLoopAsync);
    }

    public FakePortalMode Mode { get; set; } = FakePortalMode.RedirectSuccess;

    public Uri Root => new($"{_origin}/");

    public Uri WarmupUri => new($"{_origin}/portal");

    public Uri LoginUri => new($"{_origin}/portal/login");

    /// <summary>WebCC 门户的全部业务地址（靠 DoWhat 分派）。</summary>
    public Uri AuthUri => new($"{_origin}/Auth.ashx");

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

    /// <summary>收到过几次 OpenNet（选套餐开网）。</summary>
    public int OpenNetCount => Volatile.Read(ref _openNets);

    /// <summary>让 OpenNet 回「同时登录数已达上限」。</summary>
    public bool RejectOpenNetWithDeviceLimit { get; set; }

    /// <summary>模拟新设备首次上线：OpenNet 回 Result=192 + Token，要轮询 ReConnect 成功后才放行。</summary>
    public bool RequireReconnect { get; set; }

    /// <summary>RequireReconnect 时，前几次 ReConnect 回 Result=wait。</summary>
    public int ReconnectWaits { get; set; } = 1;

    /// <summary>RequireReconnect 时，ReConnect 明确拒绝的文案；非空则一直拒绝。</summary>
    public string? ReconnectRejectMessage { get; set; }

    /// <summary>RequireReconnect 时，ReConnect 回复已要求重新登录。</summary>
    public bool ReconnectNeedsLogin { get; set; }

    /// <summary>OpenNet 回「套餐上线失败(须要验证手机)!」。</summary>
    public bool OpenNetPhoneVerification { get; set; }

    /// <summary>OpenNet 192 里带的 Sec（倒计时秒数）。</summary>
    public int ReconnectSeconds { get; set; } = 20;

    public int ReconnectCount => Volatile.Read(ref _reconnects);

    public int ConnectionCount => Volatile.Read(ref _connections);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        try { await _loop; } catch (OperationCanceledException) { }
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, _cts.Token);
                if (request is null) return;
                var response = BuildResponse(request);
                await stream.WriteAsync(response, _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // 客户端提前断开按正常情况处理。
            }
        }
    }

    private sealed record ParsedRequest(
        string Method,
        string Path,
        string? Cookie,
        string? Body);

    private static async Task<ParsedRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0) return null;
            total += read;
            var headerEnd = IndexOfHeaderEnd(buffer.AsSpan(0, total));
            if (headerEnd < 0) continue;
            var contentLength = ParseContentLength(buffer.AsSpan(0, headerEnd));
            if (total - (headerEnd + 4) >= contentLength) return Parse(buffer, total, headerEnd);
        }
        return null;
    }

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (var index = 0; index + 3 < span.Length; index++)
        {
            if (span[index] == (byte)'\r' && span[index + 1] == (byte)'\n'
                && span[index + 2] == (byte)'\r' && span[index + 3] == (byte)'\n')
                return index;
        }
        return -1;
    }

    private static int ParseContentLength(ReadOnlySpan<byte> header)
    {
        var text = Encoding.ASCII.GetString(header);
        foreach (var line in text.Split("\r\n"))
        {
            if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(line["Content-Length:".Length..].Trim(), out var length) ? length : 0;
        }
        return 0;
    }

    private static ParsedRequest? Parse(byte[] buffer, int total, int headerEnd)
    {
        var head = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = head.Split("\r\n");
        if (lines.Length == 0) return null;
        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return null;

        string? cookie = null;
        var contentLength = 0;
        foreach (var line in lines.Skip(1))
        {
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0) continue;
            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (string.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase)) cookie = value;
            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(value, out contentLength);
        }

        var body = contentLength > 0
            ? Encoding.UTF8.GetString(buffer, headerEnd + 4, Math.Min(contentLength, total - headerEnd - 4))
            : null;
        return new ParsedRequest(parts[0], parts[1], cookie, body);
    }

    private byte[] BuildResponse(ParsedRequest request)
    {
        _requests.Enqueue(new RecordedRequest(request.Method, request.Path, request.Body, request.Cookie));

        var (status, contentType, body, extraHeaders) = Route(request);
        var payload = Encoding.UTF8.GetBytes(body);
        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        builder.Append("Content-Type: ").Append(contentType).Append("\r\n");
        builder.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
        builder.Append("Connection: close\r\n");
        if (extraHeaders is not null) builder.Append(extraHeaders);
        builder.Append("\r\n");
        var head = Encoding.ASCII.GetBytes(builder.ToString());
        var response = new byte[head.Length + payload.Length];
        head.CopyTo(response, 0);
        payload.CopyTo(response, head.Length);
        return response;
    }

    private (string Status, string ContentType, string Body, string? ExtraHeaders) Route(ParsedRequest request)
    {
        if (request.Method == "GET" && request.Path == "/portal")
            return ("200 OK", "text/html; charset=utf-8", WarmupHtml, "Set-Cookie: JSESSIONID=fixture; Path=/\r\n");

        if (request.Method == "GET" && request.Path == "/success")
            return ("200 OK", "text/plain; charset=utf-8", "ok", null);

        if (request.Method == "POST" && request.Path == "/portal/login")
        {
            var hasSession = request.Cookie is not null
                && request.Cookie.Contains("JSESSIONID", StringComparison.OrdinalIgnoreCase);
            if (!hasSession) return ("401 Unauthorized", "text/plain; charset=utf-8", "no session", null);

            return Mode switch
            {
                FakePortalMode.RedirectSuccess => ("302 Found", "text/html; charset=utf-8", string.Empty,
                    "Location: /success\r\nSet-Cookie: portalToken=ok; Path=/\r\n"),
                FakePortalMode.JsonSuccess => ("200 OK", "application/json; charset=utf-8",
                    "{\"code\":0,\"msg\":\"ok\"}", null),
                FakePortalMode.CredentialsRejected => ("200 OK", "application/json; charset=utf-8",
                    "{\"code\":1,\"msg\":\"密码错误\"}", null),
                _ => ("200 OK", "text/html; charset=utf-8", "在线设备已达到上限，请先在其它设备下线", null)
            };
        }

        if (request.Method == "POST" && request.Path == "/Auth.ashx")
            return RouteWebCc(request);

        return ("404 Not Found", "text/plain; charset=utf-8", "not found", null);
    }

    /// <summary>WebCC 系门户：同一个地址按 DoWhat 分派，Result=true/192 混用。</summary>
    private (string Status, string ContentType, string Body, string? ExtraHeaders) RouteWebCc(ParsedRequest request)
    {
        const string Json = "application/json; charset=utf-8";
        var body = request.Body ?? string.Empty;

        if (body.Contains("\"OpenNet\"", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _openNets);
            // 真实门户在设备数超限时正是这样回：Result=false + 文案，不带任何错误码。
            if (RejectOpenNetWithDeviceLimit)
                return ("200 OK", Json, "{\"Result\":false,\"Message\":\"同时登录数已达上限！\"}", null);
            if (OpenNetPhoneVerification)
                return ("200 OK", Json, "{\"Result\":false,\"Message\":\"套餐上线失败(须要验证手机)!请先使用套餐所绑定的手机号拨打运营商电话验证。\"}", null);
            if (RequireReconnect && Volatile.Read(ref _released) == 0)
            {
                // 新设备第一次上线：Result=192 + Token + Sec，真正的放行要等 ReConnect 轮询。
                return ("200 OK", Json,
                    $"{{\"Result\":192,\"Token\":\"fixture-token\",\"Sec\":{ReconnectSeconds},\"Message\":\"新设备第一次上线，正在等待激活……\"}}", null);
            }

            Volatile.Write(ref _released, 1);
            return ("200 OK", Json, "{\"Result\":true,\"Message\":\"已上线\"}", null);
        }

        if (body.Contains("\"ReConnect\"", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _reconnects);
            if (ReconnectNeedsLogin)
                return ("200 OK", Json, "{\"Result\":false,\"Message\":\"请重新登录\"}", null);
            if (ReconnectRejectMessage is not null)
                return ("200 OK", Json, $"{{\"Result\":false,\"Message\":\"{ReconnectRejectMessage}\"}}", null);
            if (ReconnectCount <= ReconnectWaits)
                return ("200 OK", Json, "{\"Result\":\"wait\",\"Message\":\"正在激活\"}", null);

            Volatile.Write(ref _released, 1);
            return ("200 OK", Json, "{\"Result\":true,\"Message\":\"上线成功!\"}", null);
        }

        if (body.Contains("\"GetInfo\"", StringComparison.Ordinal))
        {
            // 真实门户按「OIA 中是否有条目 IP 等于本机 Data.IP」判断本机是否在线；其他设备的会话不算本机在线。
            return Volatile.Read(ref _released) == 0
                ? ("200 OK", Json,
                    "{\"Result\":true,\"Message\":\"\",\"Data\":{\"IP\":\"10.20.30.40\",\"MAC\":\"\",\"XM\":\"张三\",\"KXTC\":[{\"套餐名称\":\"学生-联通-200M\"},{\"套餐名称\":\"教师-电信-100M\"}],\"OIA\":[{\"IP\":\"10.20.30.99\",\"MAC\":\"aabbccddeeff\",\"Package\":{\"套餐名称\":\"教师-电信-100M\"}}]}}",
                    null)
                : ("200 OK", Json,
                    "{\"Result\":true,\"Message\":\"已上线\",\"Data\":{\"IP\":\"10.20.30.40\",\"MAC\":\"aabbccddeeff\",\"XM\":\"张三\",\"OIA\":[{\"IP\":\"10.20.30.40\",\"MAC\":\"aabbccddeeff\",\"Package\":{\"套餐名称\":\"教师-电信-100M\"}}]}}", null);
        }

        if (body.Contains("\"Login\"", StringComparison.Ordinal))
        {
            return Mode == FakePortalMode.CredentialsRejected
                ? ("200 OK", Json, "{\"Result\":false,\"Message\":\"密码错误\"}", null)
                : ("200 OK", Json,
                    "{\"Result\":true,\"Message\":\"身份验证成功！\"}",
                    "Set-Cookie: portalToken=ok; Path=/\r\n");
        }

        return ("404 Not Found", "text/plain; charset=utf-8", "not found", null);
    }
}
