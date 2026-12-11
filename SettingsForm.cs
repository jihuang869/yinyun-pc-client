using System.Text.RegularExpressions;

namespace YinyunClient;

/// <summary>客户端设置窗口</summary>
public sealed class SettingsForm : Form
{
    private readonly AppConfig _cfg;
    private readonly string _exeDir;
    private readonly Action<AppConfig> _onSaved;

    private TextBox _txtName = null!;
    private TextBox _txtServer = null!;
    private NumericUpDown _numPort = null!;
    private CheckBox _chkMax = null!;
    private CheckBox _chkTray = null!;
    private Label _lblTest = null!;

    public SettingsForm(AppConfig cfg, string exeDir, Action<AppConfig> onSaved)
    {
        _cfg = cfg;
        _exeDir = exeDir;
        _onSaved = onSaved;

        Text = "客户端设置";
        Size = new Size(520, 470);
        MinimumSize = new Size(480, 440);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Color.White;

        BuildUi();
        LoadValues();
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(24, 20, 24, 16),
            BackColor = Color.White,
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // ---- 表单区 ----
        var form = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            BackColor = Color.White,
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        int row = 0;

        // 应用名称
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(MakeLabel("应用名称"), 0, row);
        _txtName = new TextBox { Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei", 10), Margin = new Padding(4, 6, 4, 6) };
        form.Controls.Add(_txtName, 1, row++);

        form.Controls.Add(new Label { Text = "显示在窗口标题栏，改成你自己的名字", Dock = DockStyle.Fill,
            ForeColor = Color.Gray, Font = new Font("Microsoft YaHei", 8), Margin = new Padding(100, 0, 4, 4) }, 0, row);
        form.SetColumnSpan(form.Controls[form.Controls.Count - 1], 2);
        form.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        row++;

        // 服务地址
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(MakeLabel("音云地址"), 0, row);
        _txtServer = new TextBox { Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei", 10), Margin = new Padding(4, 6, 4, 6) };
        form.Controls.Add(_txtServer, 1, row++);

        form.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        var testRow = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(100, 0, 4, 0) };
        var btnTest = new Button
        {
            Text = "测试连接",
            AutoSize = true,
            Font = new Font("Microsoft YaHei", 9),
            Location = new Point(0, 2),
        };
        btnTest.Click += BtnTest_Click;
        _lblTest = new Label { Text = "", AutoSize = true, Location = new Point(96, 6), Font = new Font("Microsoft YaHei", 9) };
        testRow.Controls.Add(btnTest);
        testRow.Controls.Add(_lblTest);
        form.Controls.Add(testRow, 0, row);
        form.SetColumnSpan(testRow, 2);
        row++;

        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(new Label { Text = "NAS 上音云服务的地址，改完点测试确认能连上", Dock = DockStyle.Fill,
            ForeColor = Color.Gray, Font = new Font("Microsoft YaHei", 8), Margin = new Padding(100, 0, 4, 4) }, 0, row);
        form.SetColumnSpan(form.Controls[form.Controls.Count - 1], 2);
        row++;

        // 端口
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(MakeLabel("本地端口"), 0, row);
        _numPort = new NumericUpDown
        {
            Dock = DockStyle.Left,
            Minimum = 1024,
            Maximum = 65535,
            Width = 120,
            Font = new Font("Microsoft YaHei", 10),
            Margin = new Padding(4, 6, 4, 6),
        };
        form.Controls.Add(_numPort, 1, row++);

        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(new Label { Text = "被占用时会自动换一个，一般不用改", Dock = DockStyle.Fill,
            ForeColor = Color.Gray, Font = new Font("Microsoft YaHei", 8), Margin = new Padding(100, 0, 4, 8) }, 0, row);
        form.SetColumnSpan(form.Controls[form.Controls.Count - 1], 2);
        row++;

        // 启动最大化
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(new Label { Text = "", Dock = DockStyle.Fill }, 0, row);
        _chkMax = new CheckBox { Text = "启动时窗口最大化", Dock = DockStyle.Left, Font = new Font("Microsoft YaHei", 10), Margin = new Padding(4, 6, 4, 6) };
        form.Controls.Add(_chkMax, 1, row++);

        // 关闭到托盘
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(new Label { Text = "", Dock = DockStyle.Fill }, 0, row);
        _chkTray = new CheckBox { Text = "关闭窗口时最小化到托盘（不退出）", Dock = DockStyle.Left, Font = new Font("Microsoft YaHei", 10), Margin = new Padding(4, 6, 4, 6) };
        form.Controls.Add(_chkTray, 1, row++);

        root.Controls.Add(form, 0, 0);

        // ---- 按钮区 ----
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            BackColor = Color.White,
            Padding = new Padding(0, 8, 0, 0),
        };
        var btnCancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, Font = new Font("Microsoft YaHei", 9), Padding = new Padding(10, 4, 10, 4) };
        var btnSave = new Button { Text = "保存", AutoSize = true, Font = new Font("Microsoft YaHei", 9), Padding = new Padding(10, 4, 10, 4), BackColor = Color.FromArgb(16, 185, 129), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        btnSave.FlatAppearance.BorderSize = 0;
        btnSave.Click += BtnSave_Click;
        buttons.Controls.Add(btnCancel);
        buttons.Controls.Add(btnSave);
        root.Controls.Add(buttons, 0, 1);

        Controls.Add(root);
        CancelButton = btnCancel;
        AcceptButton = btnSave;
    }

    private static Label MakeLabel(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        Font = new Font("Microsoft YaHei", 10),
        TextAlign = ContentAlignment.MiddleLeft,
        Margin = new Padding(0, 6, 4, 6),
    };

    private void LoadValues()
    {
        _txtName.Text = _cfg.AppName;
        _txtServer.Text = _cfg.ServerUrl;
        _numPort.Value = Math.Max(_numPort.Minimum, Math.Min(_numPort.Maximum, _cfg.LocalPort));
        _chkMax.Checked = _cfg.StartMaximized;
        _chkTray.Checked = _cfg.CloseToTray;
    }

    private async void BtnTest_Click(object? sender, EventArgs e)
    {
        var url = (_txtServer.Text ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            _lblTest.Text = "地址格式不对";
            _lblTest.ForeColor = Color.Red;
            return;
        }
        _lblTest.Text = "正在测试…";
        _lblTest.ForeColor = Color.Gray;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var resp = await http.GetAsync(url + "/api/v1/player/music/songList/tags?source=wy&page=1");
            if (resp.IsSuccessStatusCode)
            {
                _lblTest.Text = "✓ 连接成功";
                _lblTest.ForeColor = Color.FromArgb(16, 185, 129);
            }
            else
            {
                _lblTest.Text = $"⚠ 返回 {(int)resp.StatusCode}（服务可能需登录）";
                _lblTest.ForeColor = Color.Orange;
            }
        }
        catch (Exception ex)
        {
            _lblTest.Text = "✗ 连不上：" + (ex.InnerException?.Message ?? ex.Message);
            _lblTest.ForeColor = Color.Red;
        }
    }

    private void BtnSave_Click(object? sender, EventArgs e)
    {
        var name = (_txtName.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "应用名称不能为空", "客户端设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var url = (_txtServer.Text ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            MessageBox.Show(this, "音云地址格式不对，应类似 http://192.168.5.4:9527", "客户端设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var changed = new AppConfig
        {
            AppName = name,
            ServerUrl = url,
            LocalPort = (int)_numPort.Value,
            StartMaximized = _chkMax.Checked,
            CloseToTray = _chkTray.Checked,
        };

        try
        {
            changed.Save(_exeDir);
            _onSaved(changed);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存失败：" + ex.Message, "客户端设置", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
