using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace YinyunClient;

/// <summary>
/// 独立浮动播放条窗口。
/// - 无边框、置顶、不占任务栏，可拖到屏幕任意位置；
/// - 页面是 /_player/mini.html，音频仍由主窗口的 WebView2 播放，这里只负责显示与发指令；
/// - 与主窗口共享同一个 CoreWebView2Environment（同一浏览器进程，避免 user data 目录被占用）。
/// </summary>
internal sealed class MiniPlayerForm : Form
{
    private readonly WebView2 _web;
    private readonly Action<string> _onCommand;
    private string _lastState = "";
    private bool _forceClose;

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;
    private const int ROUND = 12;

    public MiniPlayerForm(CoreWebView2Environment env, string url, Action<string> onCommand)
    {
        _onCommand = onCommand;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(24, 24, 30);
        Size = new Size(560, 106);

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Location = new Point(wa.Right - Width - 24, wa.Bottom - Height - 120);

        _web = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(24, 24, 30),
        };
        Controls.Add(_web);

        _ = InitAsync(env, url);
    }

    private async Task InitAsync(CoreWebView2Environment env, string url)
    {
        try
        {
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.WebMessageReceived += (_, args) =>
            {
                var json = args.WebMessageAsJson ?? "";
                if (json.Contains("\"type\":\"drag\"")) { StartDragMove(); return; }
                if (json.Contains("\"type\":\"close\"")) { Hide(); return; }
                _onCommand(json);
            };
            _web.CoreWebView2.Navigate(url);

            if (!string.IsNullOrEmpty(_lastState))
            {
                try { _web.CoreWebView2.PostWebMessageAsJson(_lastState); } catch { }
            }
        }
        catch { /* 初始化失败则留空窗口，不抛异常影响主程序 */ }
    }

    /// <summary>把最新播放状态推给页面（页面里 window.__onState 接收）</summary>
    public void PushState(string json)
    {
        _lastState = json;
        var core = _web.CoreWebView2;
        if (core is null) return;
        try { core.PostWebMessageAsJson(json); } catch { /* 页面未就绪时忽略 */ }
    }

    private void StartDragMove()
    {
        try
        {
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }
        catch { /* 忽略 */ }
    }

    /// <summary>由主程序真正退出时调用（否则只隐藏）</summary>
    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        using var path = new GraphicsPath();
        var r = ROUND * 2;
        var rect = ClientRectangle;
        if (rect.Width <= 0 || rect.Height <= 0) return;
        path.AddArc(rect.X, rect.Y, r, r, 180, 90);
        path.AddArc(rect.Right - r, rect.Y, r, r, 270, 90);
        path.AddArc(rect.Right - r, rect.Bottom - r, r, r, 0, 90);
        path.AddArc(rect.X, rect.Bottom - r, r, r, 90, 90);
        path.CloseAllFigures();
        Region = new Region(path);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_forceClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }
}
