using System.Drawing;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace YinyunClient;

/// <summary>
/// 独立桌面歌词窗口（酷狗风格：背景透明，只浮字）。
/// 用 GDI+ 直接绘制文字 + TransparencyKey 镂空背景 —— 比 WebView2 透明更可靠，
/// 也省掉一个浏览器实例。文字带黑色描边，任何桌面背景上都看得清。
/// 左键拖动，右键菜单可「锁定位置（鼠标穿透）」或关闭。
/// </summary>
internal sealed class DesktopLyricsForm : Form
{
    private string _cur = "";
    private string _next = "";
    private string _title = "";
    private bool _locked;
    private bool _forceClose;

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;

    public DesktopLyricsForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;

        // 用 Fuchsia 作为透明键：绘制不到的地方镂空成透明
        BackColor = Color.Fuchsia;
        TransparencyKey = Color.Fuchsia;

        Size = new Size(1000, 118);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                 | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Bottom - Height - 200);

        BuildMenu();
    }

    private void BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("锁定位置（禁止拖动）", null, (_, _) => SetLocked(!_locked));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭桌面歌词", null, (_, _) => Hide());
        ContextMenuStrip = menu;
    }

    private void SetLocked(bool on)
    {
        // 只锁位置（禁止拖动），不做鼠标穿透 —— 穿透后右键菜单也点不到，会导致无法解锁
        _locked = on;
        if (ContextMenuStrip is not null && ContextMenuStrip.Items.Count > 0)
            ContextMenuStrip.Items[0].Text = on ? "解锁位置" : "锁定位置（禁止拖动）";
    }

    /// <summary>接收主窗口转发的状态 JSON（含 lyricCur / lyricNext / title）</summary>
    public void UpdateFromState(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            _cur = r.TryGetProperty("lyricCur", out var c) ? (c.GetString() ?? "") : "";
            _next = r.TryGetProperty("lyricNext", out var n) ? (n.GetString() ?? "") : "";
            _title = r.TryGetProperty("title", out var t) ? (t.GetString() ?? "") : "";
            if (IsHandleCreated) Invalidate();
        }
        catch { /* 非法 JSON 忽略 */ }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(BackColor);   // Fuchsia，随后被 TransparencyKey 镂空

        var main = string.IsNullOrWhiteSpace(_cur)
            ? ("♪ " + (string.IsNullOrWhiteSpace(_title) ? "桌面歌词" : _title))
            : _cur;

        int pad = 20;
        int maxW = Math.Max(120, Width - pad * 2);

        // 主歌词：大字，过长自动缩字号
        using (var big = FitFont(g, main, 34f, 18f, maxW, FontStyle.Bold))
        {
            DrawOutlined(g, main, big, Color.White,
                new Rectangle(pad, 6, maxW, 62), StringAlignment.Center, 2);
        }

        // 下一行：小字
        if (!string.IsNullOrWhiteSpace(_next))
        {
            using var small = FitFont(g, _next, 17f, 12f, maxW, FontStyle.Regular);
            DrawOutlined(g, _next, small, Color.FromArgb(210, 255, 255, 255),
                new Rectangle(pad, 70, maxW, 38), StringAlignment.Center, 1);
        }
    }

    /// <summary>按最大宽度自适应字号</summary>
    private Font FitFont(Graphics g, string text, float baseSize, float minSize, int maxWidth, FontStyle style)
    {
        for (var size = baseSize; size >= minSize; size -= 2f)
        {
            var f = new Font("Microsoft YaHei", size, style, GraphicsUnit.Pixel);
            var w = g.MeasureString(text, f).Width;
            if (w <= maxWidth) return f;
            f.Dispose();
        }
        return new Font("Microsoft YaHei", minSize, style, GraphicsUnit.Pixel);
    }

    private static void DrawOutlined(Graphics g, string text, Font font, Color fill,
        Rectangle rect, StringAlignment align, int outline)
    {
        using var sf = new StringFormat
        {
            Alignment = align,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        using var outlineBrush = new SolidBrush(Color.FromArgb(210, 0, 0, 0));
        using var fillBrush = new SolidBrush(fill);

        for (var dx = -outline; dx <= outline; dx++)
        {
            for (var dy = -outline; dy <= outline; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                g.DrawString(text, font, outlineBrush,
                    new Rectangle(rect.X + dx, rect.Y + dy, rect.Width, rect.Height), sf);
            }
        }
        g.DrawString(text, font, fillBrush, rect, sf);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && !_locked)
        {
            try
            {
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            }
            catch { /* 忽略 */ }
        }
        base.OnMouseDown(e);
    }

    /// <summary>由主程序真正退出时调用（否则只隐藏）</summary>
    public void ForceClose()
    {
        _forceClose = true;
        Close();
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
