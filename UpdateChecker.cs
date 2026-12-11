using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace YinyunClient;

/// <summary>
/// 客户端自更新：查询 GitHub Releases 最新版本、下载 zip、生成"退出后替换"脚本。
/// 替换脚本必须在主程序退出后运行（Windows 下运行中的 exe/dll 无法覆盖）。
/// </summary>
internal sealed class UpdateChecker
{
    private readonly string _repo;
    private readonly string _appDir;
    private static readonly HttpClient Http = CreateHttp();

    /// <summary>当前客户端版本（去掉 v 前缀），来自 csproj 的 Version 属性。</summary>
    public string CurrentVersion { get; }

    public UpdateChecker(string repo, string appDir)
    {
        _repo = repo;
        _appDir = appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var info = Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info)) info = "1.0.0";
        var plus = info.IndexOf('+');
        if (plus > 0) info = info[..plus];
        CurrentVersion = info.TrimStart('v', 'V');
    }

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("YinyunClient-Updater/1.0");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    public sealed record UpdateInfo(bool HasUpdate, string LatestVersion, string Notes, string? AssetName);

    /// <summary>查询 GitHub 最新 Release，与当前版本比较。</summary>
    public async Task<UpdateInfo> CheckAsync(CancellationToken ct = default)
    {
        var url = $"https://api.github.com/repos/{_repo}/releases/latest";
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var latest = tag.TrimStart('v', 'V');
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";

        string? asset = null;
        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) { asset = name; break; }
            }
        }

        var has = CompareVersions(latest, CurrentVersion) > 0;
        return new UpdateInfo(has, latest, notes, asset);
    }

    /// <summary>下载最新 zip、解压到临时目录、生成替换脚本，返回脚本路径。</summary>
    public async Task<string> PrepareAsync(UpdateInfo info, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(info.AssetName))
            throw new InvalidOperationException("最新 Release 里没有找到 zip 安装包");

        var url = $"https://github.com/{_repo}/releases/latest/download/{Uri.EscapeDataString(info.AssetName)}";
        var temp = Path.Combine(Path.GetTempPath(), "yinyun-update-" + Guid.NewGuid().ToString("N"));
        var newDir = Path.Combine(temp, "new");
        Directory.CreateDirectory(newDir);

        var zip = Path.Combine(temp, "pkg.zip");
        using (var s = await Http.GetStreamAsync(url, ct))
        using (var f = File.Create(zip))
        {
            await s.CopyToAsync(f, ct);
        }

        System.IO.Compression.ZipFile.ExtractToDirectory(zip, newDir, overwriteFiles: true);

        // 用 robocopy 覆盖：保留 config.json / webview-data / cover-cache（每台电脑各自的数据）
        // bat 内容全 ASCII，避免中文编码问题；先等主进程退出再动手。
        var bat = Path.Combine(temp, "apply-update.bat");
        var script = $@"@echo off
title Yinyun Client Update
:wait
tasklist /FI ""IMAGENAME eq YinyunClient.exe"" | find /I ""YinyunClient.exe"" >nul
if not errorlevel 1 ( timeout /t 1 >nul & goto wait )
robocopy ""{newDir}"" ""{_appDir}"" /E /R:2 /W:1 /XD webview-data cover-cache /XF config.json >nul
start """" ""{Path.Combine(_appDir, "YinyunClient.exe")}""
del ""%~f0""
";
        File.WriteAllText(bat, script, new UTF8Encoding(false));
        return bat;
    }

    /// <summary>比较 1.2.3 / 1.2.3.0 这类版本串，a>b 返回正数。</summary>
    private static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        var pb = b.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        var len = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < len; i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x > y ? 1 : -1;
        }
        return 0;
    }
}
