using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;

namespace YinyunClient;

/// <summary>
/// 内嵌本地 HTTP 服务：
///  - 静态前端文件（改造后的 public/music）从本地 wwwroot 目录提供
///  - 所有 API / 音频 / 管理接口反向代理到 NAS 上的音云服务端
///  - 完整透传 Range / Content-Range，保证拖动进度条可用
/// </summary>
internal sealed class LocalServer
{
    private readonly HttpListener _listener = new();
    private readonly HttpClient _http;
    private readonly string _wwwRoot;
    private readonly string _nasBase;
    private readonly string _appDir;
    private readonly UpdateChecker _updater;
    private CancellationTokenSource? _cts;
    // 请求重启应用（地址/端口变化后需要重建本地服务）
    public event Action? RestartRequested;

    // 更新相关：check 结果缓存 + 待应用的替换脚本路径
    private UpdateChecker.UpdateInfo? _pendingUpdate;
    private string? _pendingBat;

    // 通知 UI 端：更新脚本已就绪，请退出并让脚本接管（MainForm 订阅）
    public event Action<string>? RestartForUpdateRequested;

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}/";

    // 静态文件的 MIME 映射
    private static readonly Dictionary<string, string> MimeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".mp3"] = "audio/mpeg",
        [".flac"] = "audio/flac",
        [".txt"] = "text/plain; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
    };

    public LocalServer(string wwwRoot, string nasBase, int port)
    {
        _wwwRoot = Path.GetFullPath(wwwRoot);
        _nasBase = nasBase.TrimEnd('/');
        Port = port;

        // exe 所在目录（wwwRoot 的父目录），自更新解压替换、config.json 读写都落在这里
        _appDir = Directory.GetParent(_wwwRoot)?.FullName ?? AppContext.BaseDirectory;
        _updater = new UpdateChecker("jihuang869/yinyun-pc-client", _appDir);
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,          // Cookie 由浏览器(WebView2)按本地 origin 管理
            MaxConnectionsPerServer = 64,
        };
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public void Start()
    {
        _listener.Start();
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _listener.Stop();
        _listener.Close();
        _http.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = Task.Run(() => HandleAsync(ctx, token), token);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken token)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var path = Uri.UnescapeDataString(req.Url?.AbsolutePath ?? "/");
        var query = req.Url?.Query ?? "";

        try
        {
            // ---- 1) 本地静态资源 ----
            // index.html 里引用的是 /_player/xxx，实际文件就在 wwwroot 根下
            if (TryMapStatic(path, out var localFile))
            {
                await ServeFileAsync(ctx, localFile);
                return;
            }

            // ---- 2) 酷狗封面本地缓存（导入歌单后前端直接请求这个，秒开且离线可用） ----
            if (path.StartsWith("/_kugou/cover", StringComparison.OrdinalIgnoreCase))
            {
                await HandleCoverAsync(ctx, query, token);
                return;
            }

            // ---- 3) 酷狗概念版歌单解析（本地解析，绕过后端不支持 collection 的限制） ----
            if (path.StartsWith("/_kugou/", StringComparison.OrdinalIgnoreCase))
            {
                await HandleKugouAsync(ctx, query, token);
                return;
            }

            // ---- 4) 客户端自更新接口（本地处理）----
            if (path.StartsWith("/_update/", StringComparison.OrdinalIgnoreCase))
            {
                await HandleUpdateAsync(ctx, path, token);
                return;
            }

            // ---- 4.5) 客户端配置读写（本地 config.json）----
            if (path.StartsWith("/_cfg/", StringComparison.OrdinalIgnoreCase))
            {
                await HandleConfigAsync(ctx, path, token);
                return;
            }

            // ---- 5) /js/config.js 走本地静态版（避免动态注入暴露服务端配置） ----
            // ----    其余全部反向代理到 NAS ----
            await ProxyAsync(ctx, path + query, token);
        }
        catch (Exception ex)
        {
            try
            {
                res.StatusCode = 502;
                res.ContentType = "text/plain; charset=utf-8";
                var msg = Encoding.UTF8.GetBytes($"本地客户端转发失败：{ex.Message}");
                res.ContentLength64 = msg.Length;
                await res.OutputStream.WriteAsync(msg);
            }
            catch { /* 连接已断开 */ }
        }
        finally
        {
            try { res.Close(); } catch { /* ignored */ }
        }
    }

    /// <summary>
    /// 客户端自更新端点：
    ///  GET  /_update/info   → 当前客户端版本 + 仓库地址
    ///  GET  /_update/check  → 查询 GitHub 最新版本
    ///  POST /_update/apply  → 下载并准备替换脚本（不立即执行）
    ///  POST /_update/restart→ 触发退出，由脚本接管完成替换与重启
    /// </summary>
    private async Task HandleUpdateAsync(HttpListenerContext ctx, string path, CancellationToken token)
    {
        var res = ctx.Response;
        try
        {
            if (path == "/_update/info" && ctx.Request.HttpMethod == "GET")
            {
                var json = JsonSerializer.Serialize(new
                {
                    version = _updater.CurrentVersion,
                    repo = "jihuang869/yinyun-pc-client"
                });
                await WriteJsonAsync(res, json, token);
                return;
            }

            if (path == "/_update/check" && ctx.Request.HttpMethod == "GET")
            {
                var info = await _updater.CheckAsync(token);
                _pendingUpdate = info;
                var json = JsonSerializer.Serialize(new
                {
                    hasUpdate = info.HasUpdate,
                    current = _updater.CurrentVersion,
                    latest = info.LatestVersion,
                    notes = info.Notes
                });
                await WriteJsonAsync(res, json, token);
                return;
            }

            if (path == "/_update/apply" && ctx.Request.HttpMethod == "POST")
            {
                var info = await _updater.CheckAsync(token);
                if (!info.HasUpdate && _pendingUpdate == null)
                {
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = false, error = "已是最新版本" }), token);
                    return;
                }
                _pendingBat = await _updater.PrepareAsync(info, token);
                await WriteJsonAsync(res, JsonSerializer.Serialize(new
                {
                    ok = true,
                    latest = info.LatestVersion,
                    message = "更新已下载，将在重启后完成安装"
                }), token);
                return;
            }

            if (path == "/_update/restart" && ctx.Request.HttpMethod == "POST")
            {
                if (string.IsNullOrEmpty(_pendingBat) || !File.Exists(_pendingBat))
                {
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = false, error = "没有待应用的更新" }), token);
                    return;
                }
                await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = true }), token);
                // 给前端一点时间收到响应，再触发退出
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300, token);
                    RestartForUpdateRequested?.Invoke(_pendingBat!);
                }, token);
                return;
            }

            res.StatusCode = 404;
            await WriteJsonAsync(res, "{\"error\":\"unknown update endpoint\"}", token);
        }
        catch (Exception ex)
        {
            res.StatusCode = 500;
            await WriteJsonAsync(res, JsonSerializer.Serialize(new { error = ex.Message }), token);
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, string json, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        res.Headers.Add("Cache-Control", "no-store");
        await res.OutputStream.WriteAsync(bytes, token);
    }

    /// <summary>
    /// 客户端配置端点：
    ///  GET  /_cfg/get  → 读取当前 config.json
    ///  POST /_cfg/save → 保存配置（body 为 config.json 的 JSON）
    ///  POST /_cfg/test → 探测音云地址连通性（body {serverUrl}）
    /// </summary>
    private async Task HandleConfigAsync(HttpListenerContext ctx, string path, CancellationToken token)
    {
        var res = ctx.Response;
        try
        {
            if (path == "/_cfg/get" && ctx.Request.HttpMethod == "GET")
            {
                var cfg = AppConfig.Load(_appDir);
                await WriteJsonAsync(res, JsonSerializer.Serialize(cfg), token);
                return;
            }

            if (path == "/_cfg/save" && ctx.Request.HttpMethod == "POST")
            {
                var body = await ReadBodyAsync(ctx.Request, token);
                var cfg = JsonSerializer.Deserialize<AppConfig>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (cfg == null || string.IsNullOrWhiteSpace(cfg.AppName) || string.IsNullOrWhiteSpace(cfg.ServerUrl))
                {
                    res.StatusCode = 400;
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = false, error = "应用名称和音云地址不能为空" }), token);
                    return;
                }
                // 校验地址格式
                if (!Uri.TryCreate(cfg.ServerUrl, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != "http" && uri.Scheme != "https"))
                {
                    res.StatusCode = 400;
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = false, error = "音云地址格式不对，应类似 http://192.168.1.100:9527" }), token);
                    return;
                }
                if (cfg.LocalPort < 1 || cfg.LocalPort > 65535)
                {
                    res.StatusCode = 400;
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = false, error = "本地端口应在 1-65535 之间" }), token);
                    return;
                }
                cfg.Save(_appDir);
                await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = true, needRestart = true }), token);
                return;
            }

            if (path == "/_cfg/restart" && ctx.Request.HttpMethod == "POST")
            {
                await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = true }), token);
                _ = Task.Run(() =>
                {
                    Thread.Sleep(300); // 给响应留出发送时间
                    RestartRequested?.Invoke();
                }, token);
                return;
            }

            if (path == "/_cfg/test" && ctx.Request.HttpMethod == "POST")
            {
                var body = await ReadBodyAsync(ctx.Request, token);
                var payload = JsonSerializer.Deserialize<JsonElement>(body);
                var serverUrl = payload.TryGetProperty("serverUrl", out var su) ? su.GetString() : null;
                if (string.IsNullOrWhiteSpace(serverUrl) ||
                    !Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != "http" && uri.Scheme != "https"))
                {
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = false, message = "地址格式不对" }), token);
                    return;
                }
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cts.CancelAfter(TimeSpan.FromSeconds(8));
                    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                    var resp = await probe.GetAsync(serverUrl.TrimEnd('/') + "/", cts.Token);
                    var code = (int)resp.StatusCode;
                    var message = code < 500
                        ? $"✓ 连接成功（HTTP {code}）"
                        : $"⚠ 服务返回 HTTP {code}";
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = code < 500, message }), token);
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(res, JsonSerializer.Serialize(new
                    {
                        ok = false,
                        message = "✗ 连不上：" + (ex.InnerException?.Message ?? ex.Message)
                    }), token);
                }
                return;
            }

            res.StatusCode = 404;
            await WriteJsonAsync(res, "{\"error\":\"unknown config endpoint\"}", token);
        }
        catch (Exception ex)
        {
            res.StatusCode = 500;
            await WriteJsonAsync(res, JsonSerializer.Serialize(new { ok = false, error = ex.Message }), token);
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest req, CancellationToken token)
    {
        using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
        return await reader.ReadToEndAsync(token);
    }

    /// <summary>
    /// 酷狗概念版歌单解析端点：/_kugou/list?id=&lt;链接或ID&gt;
    /// 在本地完成短链跳转 + H5 签名 + 拉全歌曲，返回音云歌单详情格式，
    /// 让前端"打开外部歌单"能直接吃概念版链接（后端 SDK 不支持 collection 格式）。
    /// </summary>
    private async Task HandleKugouAsync(HttpListenerContext ctx, string query, CancellationToken token)
    {
        var res = ctx.Response;
        res.Headers.Add("Access-Control-Allow-Origin", "*");
        res.ContentType = "application/json; charset=utf-8";
        try
        {
            var q = System.Web.HttpUtility.ParseQueryString(query);
            var id = q["id"] ?? "";
            if (string.IsNullOrWhiteSpace(id))
            {
                res.StatusCode = 400;
                await WriteJsonAsync(res, "{\"error\":\"缺少 id 参数\"}", token);
                return;
            }
            var json = await KugouListResolver.ResolveAsync(id);
            await WriteJsonAsync(res, json, token);
        }
        catch (Exception ex)
        {
            res.StatusCode = 500;
            var payload = JsonSerializer.Serialize(new { error = ex.Message });
            await WriteJsonAsync(res, payload, token);
        }
    }

    /// <summary>
    /// 酷狗封面端点：/_kugou/cover?hash=&lt;32位hash&gt;
    /// 读本地缓存；没有则从酷狗 CDN 下载落盘后返回。
    /// </summary>
    private static async Task HandleCoverAsync(HttpListenerContext ctx, string query, CancellationToken token)
    {
        var res = ctx.Response;
        res.Headers.Add("Access-Control-Allow-Origin", "*");
        try
        {
            var q = System.Web.HttpUtility.ParseQueryString(query);
            var hash = q["hash"] ?? "";
            var bytes = await KugouCoverCache.GetAsync(hash, token);
            if (bytes == null)
            {
                res.StatusCode = 404;
                res.ContentType = "text/plain; charset=utf-8";
                var msg = Encoding.UTF8.GetBytes("cover not found");
                res.ContentLength64 = msg.Length;
                await res.OutputStream.WriteAsync(msg, token);
                return;
            }
            res.ContentType = "image/jpeg";
            res.Headers.Add("Cache-Control", "public, max-age=604800, immutable");
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, token);
        }
        catch (Exception ex)
        {
            res.StatusCode = 500;
            var msg = Encoding.UTF8.GetBytes(ex.Message);
            res.ContentLength64 = msg.Length;
            await res.OutputStream.WriteAsync(msg, token);
        }
    }

    /// <summary>把 URL 路径映射到本地静态文件</summary>
    private bool TryMapStatic(string path, out string file)
    {
        file = "";
        string rel;

        if (path == "/" || path == "/index.html")
            rel = "index.html";
        else if (path.StartsWith("/_player/", StringComparison.OrdinalIgnoreCase))
            rel = path.Substring("/_player/".Length).Replace('/', Path.DirectorySeparatorChar);
        else if (path == "/manifest.json" || path == "/sw.js")
            rel = path.TrimStart('/');
        else
            return false;

        // 防目录穿越
        var full = Path.GetFullPath(Path.Combine(_wwwRoot, rel));
        if (!full.StartsWith(_wwwRoot, StringComparison.OrdinalIgnoreCase)) return false;
        if (!System.IO.File.Exists(full)) return false;

        file = full;
        return true;
    }

    private async Task ServeFileAsync(HttpListenerContext ctx, string file)
    {
        var res = ctx.Response;
        var ext = Path.GetExtension(file);
        res.ContentType = MimeMap.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";

        var info = new FileInfo(file);
        res.ContentLength64 = info.Length;
        res.Headers.Add("Cache-Control", "no-cache");

        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, true);
        await fs.CopyToAsync(res.OutputStream, 64 * 1024);
    }

    /// <summary>反向代理到 NAS，流式转发（支持 Range / 206 断点续播）</summary>
    private async Task ProxyAsync(HttpListenerContext ctx, string pathWithQuery, CancellationToken token)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var target = _nasBase + pathWithQuery;

        using var upstreamReq = new HttpRequestMessage(new HttpMethod(req.HttpMethod), target);

        // 转发请求头（跳过 hop-by-hop 与 Host，让 HttpClient 按目标主机自动设置）
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding",
            "Upgrade", "Expect", "Accept-Encoding"
        };
        foreach (string key in req.Headers.AllKeys)
        {
            if (string.IsNullOrEmpty(key) || skip.Contains(key)) continue;
            var values = req.Headers.GetValues(key);
            if (values is null || values.Length == 0) continue;
            if (!upstreamReq.Headers.TryAddWithoutValidation(key, values))
            {
                // Content-* 这类实体头放 Content 里
                foreach (var v in values) upstreamReq.Headers.TryAddWithoutValidation(key, v);
            }
        }

        // 转发请求体（POST / PUT / PATCH）
        if (req.HasEntityBody)
        {
            var ms = new MemoryStream();
            await req.InputStream.CopyToAsync(ms);
            ms.Position = 0;
            var content = new StreamContent(ms);
            var ct = req.ContentType;
            if (!string.IsNullOrEmpty(ct)) content.Headers.TryAddWithoutValidation("Content-Type", ct);
            // Range 是请求头不是实体头，上面已转发；这里补 Content-Length 由 HttpClient 自动处理
            upstreamReq.Content = content;
        }

        using var upstreamRes = await _http.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, token);

        res.StatusCode = (int)upstreamRes.StatusCode;
        res.StatusDescription = upstreamRes.ReasonPhrase ?? "";

        // 转发响应头（跳过 hop-by-hop 与可能冲突的头）
        var skipRes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Transfer-Encoding", "Connection", "Keep-Alive", "Proxy-Connection",
            "Upgrade", "Content-Length", "Content-Encoding"
        };
        foreach (var h in upstreamRes.Headers)
        {
            if (skipRes.Contains(h.Key)) continue;
            try { res.Headers.Add(h.Key, string.Join(",", h.Value)); } catch { /* 忽略非法头 */ }
        }
        foreach (var h in upstreamRes.Content.Headers)
        {
            if (skipRes.Contains(h.Key)) continue;
            try
            {
                if (h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && h.Value.FirstOrDefault() is string ct)
                    res.ContentType = ct;
                else
                    res.Headers.Add(h.Key, string.Join(",", h.Value));
            }
            catch { /* 忽略非法头 */ }
        }

        await using var stream = await upstreamRes.Content.ReadAsStreamAsync(token);
        await stream.CopyToAsync(res.OutputStream, 64 * 1024, token);
    }

    public static bool IsPortAvailable(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch { return false; }
    }
}
