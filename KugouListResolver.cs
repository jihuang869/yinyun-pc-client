using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YinyunClient;

/// <summary>
/// 酷狗概念版歌单解析器。
/// 概念版分享链接(t1.kugou.com 短链)在浏览器端拿不到 302 跳转后的歌单 ID（无 CORS），
/// 且音云后端 SDK 不认识 collection_xxx 格式（一直重试失败）。
/// 这里在客户端本地服务端完成：跟随短链 -> 提取 global_specialid -> H5 签名 ->
/// 调酷狗 get_other_list_file 分页拉全 -> 转成音云歌曲格式，供前端"打开外部歌单"直接使用。
/// </summary>
internal static class KugouListResolver
{
    private const string SignKey = "NVPh5oo715z5DIWAeQlhMDsWXXQV4hwt";
    private const string ListApi = "https://pubsongscdn.kugou.com/v2/get_other_list_file";
    private const string Ua = "Mozilla/5.0 (iPhone; CPU iPhone OS 11_0 like Mac OS X) AppleWebKit/604.1.38 Version/11.0 Mobile/15A372 Safari/604.1";

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,   // 需要跟随短链跳转
            MaxAutomaticRedirections = 5,
            UseCookies = false,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Ua);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://m3ws.kugou.com/");
        return c;
    }

    /// <summary>解析入口。input 可以是短链 / 分享页URL / collection ID。返回音云歌单详情 JSON。</summary>
    public static async Task<string> ResolveAsync(string input)
    {
        var gid = await ExtractGidAsync(input);
        if (string.IsNullOrEmpty(gid))
            throw new Exception("无法从链接中解析出歌单 ID（支持概念版分享链接或 collection ID）");

        var songs = new List<Dictionary<string, object?>>();
        var seen = new HashSet<string>();
        int page = 1, count = -1;
        const int pageSize = 100;

        while (true)
        {
            var body = await FetchPageAsync(gid, page, pageSize);
            if (body.ValueKind != JsonValueKind.Object) break;
            if (GetInt(body, "error_code") != 0)
            {
                var msg = GetStr(body, "errmsg");
                throw new Exception($"酷狗接口错误 {GetInt(body, "error_code")}：{msg}");
            }
            var data = GetObj(body, "data");
            if (count < 0) count = GetInt(data, "count");
            var infos = GetArray(data, "info");
            if (infos.GetArrayLength() == 0) break;

            foreach (var s in infos.EnumerateArray())
            {
                var song = ConvertSong(s);
                var h = song["hash"] as string ?? "";
                if (h.Length > 0 && !seen.Add(h)) continue;
                songs.Add(song);
            }
            if (songs.Count >= count && count > 0) break;
            if (infos.GetArrayLength() < pageSize) break;
            page++;
            if (page > 50) break;
            await Task.Delay(150);
        }

        // 组装成音云 songList/detail 期望的结构
        // 封面：img 指向本地缓存端点（前端 lazyLoad 会去取，本地服务从酷狗 CDN 下载并落盘）。
        // 同时后台并发预热整张歌单的封面，导入后立刻有图且离线可用。
        var hashesForCover = songs
            .Select(s => s["hash"] as string ?? "")
            .Where(KugouCoverCache.IsValidHash)
            .ToList();
        KugouCoverCache.Prefetch(hashesForCover);

        var playlistCover = songs.Count > 0 ? (songs[0]["img"] as string) : null;
        var result = new Dictionary<string, object?>
        {
            ["info"] = new Dictionary<string, object?>
            {
                ["name"] = $"酷狗收藏集 {ExtractListLabel(gid)}",
                ["author"] = "酷狗概念版",
                ["desc"] = $"从酷狗概念版导入，原始 ID：{gid}",
                ["total"] = songs.Count,
                ["img"] = playlistCover,
                ["cover"] = playlistCover,
                ["pic"] = playlistCover,
            },
            ["list"] = songs,
            ["total"] = songs.Count,
        };
        return JsonSerializer.Serialize(result, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>从短链/分享页URL/裸ID 提取 global_specialid</summary>
    private static async Task<string> ExtractGidAsync(string input)
    {
        input = input.Trim();
        // 裸 collection ID
        if (Regex.IsMatch(input, @"^collection_[\d_]+$")) return input;

        // 裸三段式 ID（如 3_379754346_89_0），补 collection_ 前缀
        if (Regex.IsMatch(input, @"^\d+_\d+_\d+(_\d+)?$")) return "collection_" + input;

        string url = input;
        // 纯短码（如 4DVx7eaG7V2）补全成短链
        if (Regex.IsMatch(input, @"^[A-Za-z0-9]{6,12}$")) url = "https://t1.kugou.com/" + input;

        // 从"分享文案"里提取链接（用户常直接粘贴整段分享文本）
        if (!Regex.IsMatch(url, @"https?://", RegexOptions.IgnoreCase))
        {
            var mText = Regex.Match(input, @"https?://[^\s，,。]+");
            if (mText.Success) url = mText.Value;
        }

        // 跟随短链跳转拿到最终 URL（服务端不受 CORS 限制）
        if (Regex.IsMatch(url, @"https?://t[0-9]?\.kugou\.com/", RegexOptions.IgnoreCase))
        {
            try
            {
                using var resp = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                url = resp.RequestMessage?.RequestUri?.ToString() ?? url;
            }
            catch { /* 用原 url 兜底 */ }
        }

        // 从 URL 参数里取
        try
        {
            var q = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
            var gid = q["global_specialid"];
            if (string.IsNullOrEmpty(gid) || gid == "-") gid = q["global_collection_id"];
            if (!string.IsNullOrEmpty(gid) && gid != "-" && gid.StartsWith("collection_")) return gid;
        }
        catch { }

        // 兜底：正则找 collection_xxx
        var m = Regex.Match(url, @"collection_[\d_]+");
        return m.Success ? m.Value : "";
    }

    /// <summary>H5 签名：参数排序后 key=value&... 前后加密钥做 MD5</summary>
    private static string Sign(SortedDictionary<string, string> p)
    {
        var sb = new StringBuilder(SignKey);
        foreach (var kv in p) sb.Append(kv.Key).Append('=').Append(kv.Value);
        sb.Append(SignKey);
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var hash = MD5.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task<JsonElement> FetchPageAsync(string gid, int page, int pageSize)
    {
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var p = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["srcappid"] = "2919",
            ["clientver"] = "20000",
            ["clienttime"] = t.ToString(),
            ["mid"] = t.ToString(),
            ["uuid"] = t.ToString(),
            ["dfid"] = "-",
            ["appid"] = "1058",
            ["global_collection_id"] = gid,
            ["module"] = "playlist",
            ["page"] = page.ToString(),
            ["pagesize"] = pageSize.ToString(),
            ["type"] = "0",
        };
        p["signature"] = Sign(p);
        var qs = string.Join("&", p.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        var resp = await Client.GetAsync($"{ListApi}?{qs}");
        var text = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    /// <summary>酷狗歌曲 -> 音云歌曲格式</summary>
    private static Dictionary<string, object?> ConvertSong(JsonElement s)
    {
        string name = GetStr(s, "name");
        var singers = GetArray(s, "singerinfo");
        var singerList = new List<string>();
        foreach (var sg in singers.EnumerateArray())
        {
            var n = GetStr(sg, "name");
            if (n.Length > 0) singerList.Add(n);
        }
        string singer = string.Join("、", singerList);
        if (singer.Length == 0 && name.Contains(" - ")) singer = name.Split(" - ")[0].Trim();
        if (singer.Length > 0 && name.Contains(" - "))
        {
            var firstPart = name.Split(" - ")[0].Trim().Replace(" ", "");
            if (string.Equals(firstPart, singer.Split('、')[0].Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
                name = name.Substring(name.IndexOf(" - ") + 3).Trim();
        }

        string hash = GetStr(s, "hash");
        var albumInfo = GetObj(s, "albuminfo");
        string album = GetStr(albumInfo, "name");
        string albumId = GetStr(s, "album_id");
        if (albumId.Length == 0) albumId = GetStr(albumInfo, "id");

        // 音质档
        var qualitys = new List<Dictionary<string, object?>>();
        var qmap = new Dictionary<string, string> { ["128"] = "128k", ["320"] = "320k", ["908"] = "flac", ["922"] = "flac24bit" };
        foreach (var g in GetArray(s, "relate_goods").EnumerateArray())
        {
            string br = GetStr(g, "bitrate");
            if (!qmap.TryGetValue(br, out var qt)) continue;
            string gh = GetStr(g, "hash");
            if (gh.Length == 0) continue;
            if (qualitys.Any(x => (string?)x["type"] == qt)) continue;
            qualitys.Add(new Dictionary<string, object?> { ["type"] = qt, ["size"] = GetStr(g, "size"), ["hash"] = gh });
        }
        if (qualitys.Count == 0 && hash.Length > 0)
            qualitys.Add(new Dictionary<string, object?> { ["type"] = "128k", ["size"] = GetStr(s, "size"), ["hash"] = hash });

        var qualityMap = new Dictionary<string, object?>();
        foreach (var q in qualitys) qualityMap[(string)q["type"]!] = q;

        // 真实封面：原始数据里的 cover 形如 http://imge.kugou.com/stdmusic/{size}/2025.../xxx.jpg
        // 注意：/stdmusic/240/{hash}.jpg 对任意 hash 都返回同一张默认图，不能用
        string coverRaw = GetStr(s, "cover");
        string coverUrl = coverRaw.Length > 0 ? coverRaw.Replace("{size}", "480") : "";
        if (coverUrl.Length == 0 && KugouCoverCache.IsValidHash(hash))
            coverUrl = KugouCoverCache.CoverUrl(hash);

        var meta = new Dictionary<string, object?>
        {
            ["songId"] = hash,
            ["albumName"] = album,
            ["albumId"] = albumId,
            ["hash"] = hash,
            ["qualitys"] = qualitys,
            ["_qualitys"] = qualityMap,
            ["picUrl"] = coverUrl.Length > 0 ? coverUrl : null,
        };

        long timelen = GetLong(s, "timelen");
        string interval = timelen > 0 ? $"{timelen / 1000 / 60:00}:{timelen / 1000 % 60:00}" : "";

        return new Dictionary<string, object?>
        {
            ["id"] = "kg_" + hash,
            ["source"] = "kg",
            ["name"] = name,
            ["singer"] = singer,
            ["interval"] = interval,
            ["albumName"] = album,
            ["albumId"] = albumId,
            ["songmid"] = hash,
            ["hash"] = hash,
            ["qualitys"] = qualitys,
            ["_qualitys"] = qualityMap,
            ["meta"] = meta,
            ["img"] = coverUrl.Length > 0 ? coverUrl : null,
            ["pic"] = coverUrl.Length > 0 ? coverUrl : null,
        };
    }

    // --- JsonElement 安全读取助手 ---
    private static JsonElement GetObj(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;
    private static JsonElement GetArray(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v : default;
    private static string GetStr(JsonElement e, string key)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => ""
        };
    }
    private static int GetInt(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) ? n : 0;
    private static long GetLong(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.TryGetInt64(out var n) ? n : 0;

    private static string ExtractListLabel(string gid)
    {
        // collection_3_<userid>_<listid>_0 -> 取 listid
        var parts = gid.Split('_');
        return parts.Length >= 4 ? parts[3] : gid;
    }
}
