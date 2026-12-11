using System.Net;

namespace YinyunClient;

/// <summary>
/// 酷狗封面本地缓存。
/// 酷狗概念版歌单接口本身不返回封面字段，但封面可以用 hash 直接拼出来：
///   https://imge.kugou.com/stdmusic/240/{hash}.jpg
/// 这里在导入歌单时把整张歌单的封面并发下载到 exe 同目录的 cover-cache/，
/// 前端歌曲 img 指向本地 /_kugou/cover?hash=xxx，由本地服务读缓存返回，
/// 因此导入后立刻有图、断网也能看、且不会每次都去打酷狗 CDN。
/// </summary>
internal static class KugouCoverCache
{
    private const string Ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Safari/537.36";
    private const int CoverSize = 240;

    private static readonly HttpClient Client = CreateClient();
    private static readonly SemaphoreSlim Throttle = new(10);
    private static readonly object DirLock = new();

    private static string CacheDir => Path.Combine(AppContext.BaseDirectory, "cover-cache");

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            UseCookies = false,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Ua);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.kugou.com/");
        return c;
    }

    public static bool IsValidHash(string? hash) =>
        !string.IsNullOrWhiteSpace(hash) && hash.Length == 32 && hash.All(Uri.IsHexDigit);

    /// <summary>歌曲 img 里要填的本地地址</summary>
    public static string CoverUrl(string hash) => $"/_kugou/cover?hash={hash}";

    private static string GetCachePath(string hash) => Path.Combine(CacheDir, hash + ".jpg");

    private static bool IsCached(string hash)
    {
        try
        {
            var p = GetCachePath(hash);
            return File.Exists(p) && new FileInfo(p).Length > 100;
        }
        catch { return false; }
    }

    /// <summary>取一张封面：优先读本地缓存，没有则从酷狗下载并落盘。</summary>
    public static async Task<byte[]?> GetAsync(string hash, CancellationToken token = default)
    {
        if (!IsValidHash(hash)) return null;
        var path = GetCachePath(hash);

        if (IsCached(hash))
        {
            try { return await File.ReadAllBytesAsync(path, token); }
            catch { /* 读失败就重新下 */ }
        }

        await Throttle.WaitAsync(token);
        try
        {
            if (IsCached(hash))
            {
                try { return await File.ReadAllBytesAsync(path, token); }
                catch { }
            }

            var url = $"https://imge.kugou.com/stdmusic/{CoverSize}/{hash}.jpg";
            using var resp = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (!resp.IsSuccessStatusCode) return null;

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(token);
            if (bytes.Length < 100) return null;

            try
            {
                lock (DirLock) Directory.CreateDirectory(CacheDir);
                var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllBytesAsync(tmp, bytes, token);
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                }
                File.Move(tmp, path);
            }
            catch { /* 缓存写失败不影响本次返回 */ }

            return bytes;
        }
        catch { return null; }
        finally { Throttle.Release(); }
    }

    /// <summary>歌单导入后后台并发预热整张歌单的封面，不阻塞解析结果返回。</summary>
    public static void Prefetch(IEnumerable<string> hashes)
    {
        var list = hashes.Where(IsValidHash).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(h => !IsCached(h)).ToList();
        if (list.Count == 0) return;

        _ = Task.Run(async () =>
        {
            foreach (var h in list)
            {
                try { await GetAsync(h); }
                catch { /* 单张失败继续 */ }
            }
        });
    }
}
