using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace YinyunClient;

public partial class MainForm : Form
{
    private AppConfig _cfg;
    private LocalServer? _server;
    private WebView2? _web;
    private ToolStripStatusLabel _status = null!;
    private ToolStripStatusLabel _link = null!;
    private int _activePort;

    private NotifyIcon? _tray;
    private bool _reallyExit;                 // 只有托盘菜单「退出」才置 true
    private bool _trayHintShown;              // 首次缩到托盘的提示只弹一次
    private FormWindowState _stateBeforeHide = FormWindowState.Normal;

    // 独立子窗口：浮动播放条 / 桌面歌词（与主窗口共享同一个浏览器环境）
    private CoreWebView2Environment? _env;
    private MiniPlayerForm? _miniForm;
    private DesktopLyricsForm? _lyricsForm;
    private string _lastStateJson = "";

    public MainForm()
    {
        var exeDir = AppContext.BaseDirectory;
        _cfg = AppConfig.Load(exeDir);
        Text = _cfg.AppName;

        InitializeComponent(exeDir);

        FormClosing += OnFormClosing;
        Shown += OnShown;
    }

    private void InitializeComponent(string exeDir)
    {
        SuspendLayout();

        // ---- 窗口 ----
        Text = _cfg.AppName;
        Size = new Size(1360, 860);
        MinimumSize = new Size(980, 620);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = _cfg.StartMaximized ? FormWindowState.Maximized : FormWindowState.Normal;
        BackColor = Color.FromArgb(18, 18, 24);
        Icon = LoadIcon(exeDir);

        // ---- WebView2（占满整个窗口，不再有顶部工具栏）----
        // 「客户端设置」入口在网页左侧菜单里（postMessage 'openClientSettings'），
        // 顶部那条 ToolStrip 属于重复入口，已移除。
        _web = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(18, 18, 24),
        };
        Controls.Add(_web);

        // ---- 底部状态栏 ----
        var statusStrip = new StatusStrip { Dock = DockStyle.Bottom, SizingGrip = false };
        _status = new ToolStripStatusLabel("正在启动…") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        _link = new ToolStripStatusLabel("") { TextAlign = ContentAlignment.MiddleRight };
        statusStrip.Items.AddRange(new ToolStripItem[] { _status, _link });
        Controls.Add(statusStrip);

        ResumeLayout(false);

        // ---- 系统托盘 ----
        InitTray(exeDir);
    }

    /// <summary>创建托盘图标与右键菜单</summary>
    private void InitTray(string exeDir)
    {
        var icon = LoadIcon(exeDir) ?? SystemIcons.Application;

        var menu = new ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowFromTray());
        menu.Items.Add("客户端设置", null, (_, _) => { ShowFromTray(); OpenSettings(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("浮动播放条", null, (_, _) => ToggleMiniPlayer());
        menu.Items.Add("桌面歌词", null, (_, _) => ToggleDesktopLyrics());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitApp());

        var title = _cfg.AppName ?? "音云音乐";
        if (title.Length > 60) title = title[..60];   // NotifyIcon.Text 上限 63

        _tray = new NotifyIcon
        {
            Icon = icon,
            Text = title,
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    /// <summary>隐藏窗口到托盘（不退出程序）</summary>
    private void HideToTray()
    {
        _stateBeforeHide = WindowState == FormWindowState.Minimized
            ? FormWindowState.Normal
            : WindowState;

        // 先瞬时隐形再隐藏：避免看到 Windows 把窗口"缩向任务栏"的过渡动画
        try { Opacity = 0; } catch { }
        Hide();
        try { Opacity = 1; } catch { }   // 窗口已隐藏，恢复不透明度供下次显示

        if (!_trayHintShown && _tray is not null)
        {
            _trayHintShown = true;
            try
            {
                _tray.ShowBalloonTip(3000, _cfg.AppName, "程序已最小化到托盘，双击图标可重新打开。", ToolTipIcon.Info);
            }
            catch { /* 气泡提示不支持时忽略 */ }
        }
    }

    /// <summary>从托盘恢复窗口 / 把已有窗口唤回前台</summary>
    private void ShowFromTray()
    {
        // 互斥：显示主窗口时自动关闭浮动播放条
        if (_miniForm is { IsDisposed: false, Visible: true }) _miniForm.Hide();

        // 窗口被隐藏到托盘：按隐藏前的状态恢复
        if (!Visible)
        {
            Show();
            WindowState = _stateBeforeHide == FormWindowState.Maximized
                ? FormWindowState.Maximized
                : FormWindowState.Normal;
        }
        // 窗口只是最小化：还原（保留最大化前的状态）
        else if (WindowState == FormWindowState.Minimized)
        {
            WindowState = _stateBeforeHide == FormWindowState.Maximized
                ? FormWindowState.Maximized
                : FormWindowState.Normal;
        }
        // 已经可见：保持原样（尤其是最大化状态不要被改成普通大小），只置前
        Activate();
        BringToFront();
    }

    /// <summary>真正退出程序</summary>
    private void ExitApp()
    {
        _reallyExit = true;
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        Close();
    }

    /// <summary>切换独立浮动播放条窗口（主窗口关闭/隐藏后它依然存在）</summary>
    private void ToggleMiniPlayer()
    {
        if (_env is null || _server is null)
        {
            _tray?.ShowBalloonTip(2500, _cfg.AppName, "客户端尚未初始化完成，请稍后再试。", ToolTipIcon.Warning);
            return;
        }

        if (_miniForm is { IsDisposed: false })
        {
            if (_miniForm.Visible) _miniForm.Hide();
            else
            {
                _miniForm.Show(); _miniForm.Activate(); _miniForm.BringToFront();
                if (Visible) HideToTray();   // 互斥：显示条形时收起主页
            }
            return;
        }

        _miniForm = new MiniPlayerForm(_env, _server.Url + "_player/mini.html", HandleChildCommand);
        _miniForm.FormClosed += (_, _) => _miniForm = null;
        _miniForm.Show();
        if (!string.IsNullOrEmpty(_lastStateJson)) _miniForm.PushState(_lastStateJson);
        if (Visible) HideToTray();   // 互斥：显示条形时收起主页
    }

    /// <summary>切换桌面歌词窗口（主窗口关闭/隐藏后它依然存在）</summary>
    private void ToggleDesktopLyrics()
    {
        if (_env is null || _server is null)
        {
            _tray?.ShowBalloonTip(2500, _cfg.AppName, "客户端尚未初始化完成，请稍后再试。", ToolTipIcon.Warning);
            return;
        }

        if (_lyricsForm is { IsDisposed: false })
        {
            if (_lyricsForm.Visible) _lyricsForm.Hide();
            else { _lyricsForm.Show(); _lyricsForm.Activate(); _lyricsForm.BringToFront(); }
            return;
        }

        _lyricsForm = new DesktopLyricsForm();
        _lyricsForm.FormClosed += (_, _) => _lyricsForm = null;
        _lyricsForm.Show();
        if (!string.IsNullOrEmpty(_lastStateJson)) _lyricsForm.UpdateFromState(_lastStateJson);
    }

    /// <summary>子窗口发来的命令（播放/暂停/切歌/跳转）→ 转发给主页面执行</summary>
    private void HandleChildCommand(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var t) || t.GetString() != "cmd") return;
            if (!root.TryGetProperty("action", out var a)) return;
            var action = a.GetString();
            if (string.IsNullOrEmpty(action)) return;

            string? js = action switch
            {
                "toggle" => "window.LxBridge&&window.LxBridge.command('toggle')",
                "next" => "window.LxBridge&&window.LxBridge.command('next')",
                "prev" => "window.LxBridge&&window.LxBridge.command('prev')",
                "seek" => BuildSeekJs(root),
                _ => null
            };
            if (js is null) return;

            var core = _web?.CoreWebView2;
            if (core is null) return;
            if (InvokeRequired) BeginInvoke(new Action(() => _ = core.ExecuteScriptAsync(js)));
            else _ = core.ExecuteScriptAsync(js);
        }
        catch { /* 非法消息忽略 */ }
    }

    private static string BuildSeekJs(System.Text.Json.JsonElement root)
    {
        double ratio = 0;
        if (root.TryGetProperty("ratio", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.Number)
            r.TryGetDouble(out ratio);
        if (ratio < 0) ratio = 0;
        if (ratio > 1) ratio = 1;
        var s = ratio.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"window.LxBridge&&window.LxBridge.command('seek',{s})";
    }

    private Icon? LoadIcon(string exeDir)
    {
        var ico = Path.Combine(exeDir, "app.ico");
        if (File.Exists(ico))
        {
            try { return new Icon(ico); }
            catch { /* 文件损坏则回退 */ }
        }

        // 回退：从 exe 自身提取嵌入图标（csproj 里的 ApplicationIcon）
        try
        {
            var extracted = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (extracted is not null) return extracted;
        }
        catch { /* 忽略 */ }

        return null;
    }

    private async void OnShown(object? sender, EventArgs e)
    {
        try
        {
            // 端口检测：被占用则自动换一个可用端口（配置里指定的端口优先）
            var port = _cfg.LocalPort;
            if (!LocalServer.IsPortAvailable(port))
            {
                port = FindFreePort();
                SetStatus($"端口 {_cfg.LocalPort} 被占用，已改用 {port}");
            }
            else
            {
                SetStatus("正在加载前端…");
            }

            var exeDir = AppContext.BaseDirectory;
            var wwwRoot = Path.Combine(exeDir, "wwwroot");
            if (!Directory.Exists(wwwRoot) || !File.Exists(Path.Combine(wwwRoot, "index.html")))
            {
                MessageBox.Show(this,
                    $"找不到前端文件：\n{wwwRoot}\\index.html\n\n请确认 wwwroot 目录与 exe 在同一目录。",
                    _cfg.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                SetStatus("前端文件缺失");
                return;
            }

            _server = new LocalServer(wwwRoot, _cfg.ServerUrl, port);
            // 自更新：脚本已就绪时，启动替换脚本并强制退出（脚本会等本进程结束后覆盖文件再拉起）
            _server.RestartForUpdateRequested += batPath =>
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c start \"\" \"{batPath}\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    System.Diagnostics.Process.Start(psi);
                }
                catch { /* 启动脚本失败则不退出，避免卡死在半更新状态 */ }

                BeginInvoke(new Action(() =>
                {
                    _reallyExit = true;
                    Close();
                }));
            };
            // 配置变更生效：拉起新进程后退出当前进程
            _server.RestartRequested += () =>
            {
                try
                {
                    var exe = Application.ExecutablePath;
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = AppContext.BaseDirectory
                    });
                }
                catch { /* 拉起失败则不退，保证用户还能手动重启 */ return; }

                BeginInvoke(new Action(() =>
                {
                    _reallyExit = true;
                    Close();
                }));
            };
            _server.Start();
            _activePort = port;

            // WebView2 用户数据放到 exe 同目录，保留登录状态
            var userData = Path.Combine(exeDir, "webview-data");
            Directory.CreateDirectory(userData);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            _env = env;   // 保存给浮动条 / 桌面歌词窗口复用（共享同一浏览器进程）
            await _web!.EnsureCoreWebView2Async(env);

            // 允许本地页面访问（同源），隐藏默认右键之外的东西不影响
            _web.CoreWebView2.WebMessageReceived += (_, args) =>
            {
                var json = args.WebMessageAsJson ?? "";
                if (json.Contains("openClientSettings"))
                {
                    BeginInvoke(new Action(OpenSettings));
                    return;
                }
                if (json.Contains("openMiniPlayer"))
                {
                    BeginInvoke(new Action(ToggleMiniPlayer));
                    return;
                }
                // 播放状态：转发给已打开的独立子窗口（浮动条 / 桌面歌词）
                if (json.Contains("\"type\":\"state\""))
                {
                    _lastStateJson = json;
                    _miniForm?.PushState(json);
                    _lyricsForm?.UpdateFromState(json);
                }
            };
            _web.CoreWebView2.Navigate(_server.Url);

            _link.Text = $"服务 {_cfg.ServerUrl}";
            SetStatus("就绪");
        }
        catch (Exception ex)
        {
            SetStatus("启动失败");
            MessageBox.Show(this, ex.ToString(), "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static int FindFreePort()
    {
        for (var p = 18796; p < 19000; p++)
            if (LocalServer.IsPortAvailable(p)) return p;
        return 0;
    }

    private void OpenSettings()
    {
        var exeDir = AppContext.BaseDirectory;
        var draft = _cfg.Clone();
        using var dlg = new SettingsForm(draft, exeDir, ApplySettings);
        dlg.ShowDialog(this);
    }

    /// <summary>保存后应用新配置：改了地址/端口需要重建本地服务并重载页面</summary>
    private void ApplySettings(AppConfig fresh)
    {
        var needRestartServer = fresh.ServerUrl != _cfg.ServerUrl || fresh.LocalPort != _cfg.LocalPort;

        _cfg = fresh;
        Text = _cfg.AppName;
        if (_tray is not null)
        {
            var title = _cfg.AppName ?? "音云音乐";
            _tray.Text = title.Length > 60 ? title[..60] : title;
        }
        WindowState = _cfg.StartMaximized ? FormWindowState.Maximized : FormWindowState.Normal;
        _link.Text = $"服务 {_cfg.ServerUrl}";

        if (needRestartServer && _web?.CoreWebView2 is not null)
        {
            try
            {
                _server?.Stop();
                var exeDir = AppContext.BaseDirectory;
                var wwwRoot = Path.Combine(exeDir, "wwwroot");
                var port = LocalServer.IsPortAvailable(_cfg.LocalPort) ? _cfg.LocalPort : FindFreePort();
                _server = new LocalServer(wwwRoot, _cfg.ServerUrl, port);
                _server.Start();
                _activePort = port;
                _web.CoreWebView2.Navigate(_server.Url);
                SetStatus("设置已保存，已重新连接");
            }
            catch (Exception ex)
            {
                SetStatus("设置已保存，但重启服务失败：" + ex.Message);
            }
        }
        else
        {
            SetStatus("设置已保存");
        }
    }

    private void SetStatus(string text)
    {
        if (_status is not null && !_status.IsDisposed) _status.Text = text;
    }

    // 单实例：收到另一个实例启动时的广播消息 → 把本窗口唤回前台
    private static readonly uint _showWindowMsg = Program.RegisterWindowMessage(Program.ShowWindowMessageName);

    protected override void WndProc(ref Message m)
    {
        if (_showWindowMsg != 0 && (uint)m.Msg == _showWindowMsg)
        {
            if (!IsDisposed)
                BeginInvoke(new Action(ShowFromTray)); // 从托盘恢复并置顶
            return; // 不再交给基类处理
        }
        base.WndProc(ref m);
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        // 用户点右上角关闭 → 收进托盘，程序继续后台运行
        // 只排除系统关机/注销（那个必须放行，否则关不掉机）
        var canHide = !_reallyExit && _cfg.CloseToTray
            && e.CloseReason != CloseReason.WindowsShutDown;

        if (canHide)
        {
            e.Cancel = true;
            // 延后到本次关闭事件处理完再隐藏，避免系统关闭过渡动画与隐藏动作打架
            BeginInvoke(new Action(HideToTray));
            return;
        }

        // 真正退出：一并关闭独立子窗口
        try { _miniForm?.ForceClose(); } catch { }
        try { _lyricsForm?.ForceClose(); } catch { }

        _server?.Stop();
        _web?.Dispose();

        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
    }
}
