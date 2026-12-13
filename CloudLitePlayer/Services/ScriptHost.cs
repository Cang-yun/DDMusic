using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jint;

namespace CloudLitePlayer.Services;

internal static class ScriptHost
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const int MaxSourceBytes = 1024 * 1024;
    internal const string Argument = "--ddmusic-script-host";
    internal sealed record Request(string Code, string Method, object? Arguments, bool Lx = false);
    private sealed record Reply(JsonElement? Value, string? Error);

    public static async Task<JsonElement> CallAsync(Request request, CancellationToken ct, string? executable = null)
    {
        string exe = executable ?? Environment.ProcessPath ?? throw new InvalidOperationException("无法启动插件进程");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        if (executable == null && Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        start.ArgumentList.Add(Argument);
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动插件进程");
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, Json).AsMemory(), timeout.Token);
            worker.StandardInput.Close();
            string? line = await worker.StandardOutput.ReadLineAsync(timeout.Token);
            if (line == null || line.Length > 4 * MaxSourceBytes)
                throw new InvalidOperationException("插件进程没有返回有效结果");
            var reply = JsonSerializer.Deserialize<Reply>(line, Json);
            if (!string.IsNullOrWhiteSpace(reply?.Error)) throw new InvalidOperationException(reply.Error);
            return reply?.Value ?? default;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("插件执行超时");
        }
        finally
        {
            if (!worker.HasExited)
            {
                try { worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        }
    }

    public static async Task RunAsync()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
        Reply reply;
        try
        {
            var request = JsonSerializer.Deserialize<Request>(await input.ReadLineAsync(timeout.Token) ?? "", Json)
                ?? throw new InvalidDataException("插件请求无效");
            if (Encoding.UTF8.GetByteCount(request.Code) > MaxSourceBytes)
                throw new InvalidDataException("插件文件超过 1 MB");
            var value = await ExecuteAsync(request, timeout.Token);
            reply = new(value, null);
        }
        catch (Exception error)
        {
            reply = new(null, error.Message[..Math.Min(error.Message.Length, 240)]);
        }
        await output.WriteLineAsync(JsonSerializer.Serialize(reply, Json));
    }

    internal static async Task<JsonElement> ExecuteAsync(Request request, CancellationToken ct)
    {
        using var client = SourceHttp.CreateClient();
        using var engine = new Engine(options =>
        {
            options.ExperimentalFeatures = ExperimentalFeature.TaskInterop;
            options.MaxStatements(250_000);
            options.LimitMemory(48 * 1024 * 1024);
            options.CancellationToken(ct);
            options.Constraints.MaxRecursionDepth = 64;
            options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(200);
            options.Constraints.PromiseTimeout = TimeSpan.FromSeconds(12);
        });

        engine.SetValue("__request", new Func<string, string, bool, Task<string>>(async (url, payload, lxRequest) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var options = doc.RootElement;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (options.Get("headers") is { ValueKind: JsonValueKind.Object } raw)
                    foreach (var pair in raw.EnumerateObject())
                        if (pair.Value.ValueKind == JsonValueKind.String && pair.Value.GetString() is { } header)
                            headers[pair.Name] = header;
                bool form = options.Get("form") is { ValueKind: JsonValueKind.Object };
                string? body = form
                    ? string.Join("&", options.Get("form").EnumerateObject().Select(pair =>
                        Uri.EscapeDataString(pair.Name) + "=" + Uri.EscapeDataString(pair.Value.ToString())))
                    : options.Get("body") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } data
                        ? data.ValueKind == JsonValueKind.String ? data.GetString() : data.GetRawText()
                        : null;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(options.Int("timeout", 10000), 250, 12000)));
                using var response = await SourceHttp.SendAsync(client, url, deadline.Token, options.Str("method", "GET"), body, headers,
                    contentType: form ? "application/x-www-form-urlencoded" : "application/json", allowHttp: lxRequest, lxRequest: lxRequest);
                if (!lxRequest)
                {
                    string text = await SourceHttp.ReadTextAsync(response.Content, 2 * MaxSourceBytes, deadline.Token);
                    return JsonSerializer.Serialize(new { status = (int)response.StatusCode, text }, Json);
                }
                var bytes = await SourceHttp.ReadBytesAsync(response.Content, 2 * MaxSourceBytes, deadline.Token);
                var responseHeaders = response.Headers.Concat(response.Content.Headers).GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key.ToLowerInvariant(), group => string.Join(", ", group.SelectMany(pair => pair.Value)));
                return JsonSerializer.Serialize(new { status = (int)response.StatusCode, statusMessage = response.ReasonPhrase,
                    headers = responseHeaders, raw = Convert.ToBase64String(bytes), bytes = bytes.Length, text = Encoding.UTF8.GetString(bytes) }, Json);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                return JsonSerializer.Serialize(new { error = error is OperationCanceledException ? "请求超时" : "插件网络请求失败" }, Json);
            }
        }));
        engine.SetValue("__delay", new Func<int, Task>(ms => Task.Delay(Math.Clamp(ms, 0, 10000), ct)));
        engine.SetValue("__md5", new Func<string, string>(text =>
            Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()));
        engine.SetValue("__fromBase64", new Func<string, string>(text =>
            Encoding.Latin1.GetString(Convert.FromBase64String(text))));
        engine.SetValue("__toBase64", new Func<string, string>(text =>
            Convert.ToBase64String(Encoding.Latin1.GetBytes(text))));
        engine.SetValue("__encodeBytes", new Func<string, string, string>((text, format) => Encoding.Latin1.GetString(format switch
        {
            "base64" => Convert.FromBase64String(text), "hex" => Convert.FromHexString(text),
            "latin1" or "binary" => Encoding.Latin1.GetBytes(text), _ => Encoding.UTF8.GetBytes(text)
        })));
        engine.SetValue("__decodeBytes", new Func<string, string, string>((text, format) => format switch
        {
            "base64" => Convert.ToBase64String(Encoding.Latin1.GetBytes(text)), "hex" => Convert.ToHexString(Encoding.Latin1.GetBytes(text)).ToLowerInvariant(),
            "latin1" or "binary" => text, _ => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(text))
        }));
        engine.SetValue("__randomBytes", new Func<int, string>(size => Encoding.Latin1.GetString(RandomNumberGenerator.GetBytes(Math.Clamp(size, 0, 65536)))));
        engine.SetValue("__args", JsonSerializer.Serialize(request.Arguments, Json));
        engine.SetValue("__method", request.Method);
        engine.SetValue("__isLx", request.Lx);
        await engine.ExecuteAsync(Prelude, cancellationToken: ct);
        await engine.ExecuteAsync(request.Code, cancellationToken: ct);
        var result = await engine.EvaluateAsync("Promise.resolve(__dispatch(__method, __args, __isLx)).then(x => JSON.stringify(x ?? null))",
            cancellationToken: ct);
        string json = result.AsString();
        if (json.Length > 4 * MaxSourceBytes) throw new InvalidDataException("插件返回的数据过大");
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private const string Prelude = """
        (() => {
        globalThis.module = { exports: {} };
        globalThis.exports = module.exports;
        const request = __request;
        const delay = __delay;
        const md5 = __md5;
        const fromBase64 = __fromBase64;
        const toBase64 = __toBase64;
        const encodeBytes = __encodeBytes;
        const decodeBytes = __decodeBytes;
        const randomBytes = __randomBytes;
        for (const key of ['__request','__delay','__md5','__fromBase64','__toBase64','__encodeBytes','__decodeBytes','__randomBytes']) delete globalThis[key];
        const bodyFromResponse = r => {
          try { return JSON.parse(r.text); } catch { return r.text; }
        };
        const buffer = Object.freeze({
          from(value, format = 'utf8') {
            const bytes = typeof value === 'string'
              ? Uint8Array.from(encodeBytes(value, String(format).toLowerCase()), c => c.charCodeAt(0))
              : Uint8Array.from(value);
            Object.defineProperty(bytes, 'toString', {value(encoding = 'utf8') {
              return decodeBytes(Array.from(this, n => String.fromCharCode(n)).join(''), String(encoding).toLowerCase());
            }});
            return bytes;
          },
          bufToString(value, format) { return buffer.from(value, 'binary').toString(format); }
        });
        const host = Object.freeze({
          async request(url, options = {}) {
            const r = JSON.parse(await request(String(url), JSON.stringify(options), false));
            if (r.error) throw new Error(r.error);
            return { status: r.status, body: bodyFromResponse(r) };
          }
        });
        globalThis.host = host;
        globalThis.console = Object.freeze({ log() {}, info() {}, warn() {}, error() {} });
        globalThis.atob = value => fromBase64(String(value));
        globalThis.btoa = value => toBase64(String(value));
        let lxHandler = null;
        let lxInfo = null;
        const lx = Object.freeze({
          env: 'desktop',
          EVENT_NAMES: Object.freeze({request:'request', inited:'inited', updateAlert:'updateAlert'}),
          utils: Object.freeze({ buffer, crypto: Object.freeze({ md5: value => md5(String(value)),
            randomBytes: size => buffer.from(randomBytes(size), 'binary') }) }),
          async on(name, handler) {
            if (name !== 'request' || typeof handler !== 'function') throw new Error('The event is not supported: ' + name);
            lxHandler = handler;
          },
          async send(name, info) {
            if (name === 'updateAlert') return;
            if (name !== 'inited' || !info || lxInfo) throw new Error('Invalid initialization event');
            lxInfo = info;
          },
          request(url, options, callback) {
            let cancelled = false;
            request(String(url), JSON.stringify(options || {}), true).then(text => {
              if (cancelled) return;
              const r = JSON.parse(text);
              if (r.error) { callback(new Error(r.error), null, null); return; }
              const body = bodyFromResponse(r);
              callback(null, { statusCode: r.status, statusMessage: r.statusMessage, headers: r.headers,
                bytes: r.bytes, raw: buffer.from(r.raw, 'base64'), body }, body);
            }, e => { if (!cancelled) callback(e, null, null); });
            return () => { cancelled = true; };
          }
        });
        globalThis.lx = lx;
        globalThis.window = Object.freeze({lx, atob: globalThis.atob, btoa: globalThis.btoa});
        globalThis.setTimeout = (callback, milliseconds = 0, ...args) => {
          const timer = { active: true };
          delay(Math.max(0, Math.min(10000, Number(milliseconds) || 0))).then(() => {
            if (timer.active) callback(...args);
          });
          return timer;
        };
        globalThis.clearTimeout = timer => { if (timer) timer.active = false; };
        globalThis.__dispatch = function(method, json, isLx) {
          const args = JSON.parse(json) ?? [];
          if (isLx || (method === 'inspect' && lxInfo)) {
            if (!lxInfo || lxInfo.status === false || !lxHandler) throw new Error('未检测到洛雪脚本初始化事件');
            if (method === 'inspect') return { lx: true, sources: lxInfo.sources };
            return lxHandler(args[0]);
          }
          const plugin = module.exports;
          if (method === 'inspect') {
            const methods = ['search','getMediaSource','getLyric','searchLyrics','getPlaylist','importPlaylist','getCharts','getChart']
              .filter(n => typeof plugin[n] === 'function');
            return { id: plugin.id, name: plugin.name, version: plugin.version, apiVersion: plugin.apiVersion,
              qualities: plugin.qualities, methods };
          }
          if (typeof plugin[method] !== 'function') return null;
          return plugin[method](...args);
        };
        })();
        """;
}
