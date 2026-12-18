using System.Diagnostics;
using System.Globalization;
using TotpTools.Totp;

namespace TotpTools.Win;

/// <summary>
/// The whole toolbox in one window: no server, no port, no browser tab.
/// Every tab is a thin shell over TotpTools.Core, which is the same code the
/// web build used, so behaviour cannot drift between the two.
/// </summary>
public sealed partial class MainForm : Form
{
    private readonly TabControl _tabs = new();
    private readonly StatusStrip _status = new();
    private readonly ToolStripStatusLabel _statusText = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

    // ---- 2FA tab
    private readonly TextBox _secret = new();
    private readonly NumericUpDown _period = new() { Minimum = 1, Maximum = 3600, Value = 30, Width = 80 };
    private readonly ComboBox _digits = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
    private readonly ComboBox _algo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    private readonly Label _code = new() { AutoSize = true, Font = new Font("Consolas", 34, FontStyle.Bold) };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 30, Value = 30, Width = 320, Height = 6 };
    private readonly Label _remaining = new() { AutoSize = true };

    // ---- 批量 tab
    private readonly TextBox _batchIn = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, Height = 110 };
    private readonly DataGridView _batchGrid = new() { ReadOnly = true, AllowUserToAddRows = false };

    // ---- 扫码 tab
    private readonly Label _scanInfo = new() { AutoSize = true };
    private readonly Label _scanCode = new() { AutoSize = true, Font = new Font("Consolas", 28, FontStyle.Bold) };
    private readonly PictureBox _scanPreview = new() { SizeMode = PictureBoxSizeMode.Zoom, Width = 220, Height = 220, BorderStyle = BorderStyle.FixedSingle };

    // ---- Cookie tab
    private readonly TextBox _cookieIn = new() { Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, Height = 120, Font = new Font("Consolas", 9) };
    private readonly ComboBox _cookieFrom = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly ComboBox _cookieTo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly TextBox _cookieOut = new() { Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, Height = 140, Font = new Font("Consolas", 9) };

    // ---- 邮件 tab
    private readonly TextBox _mailToken = new() { Multiline = true, Height = 60, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9) };
    private readonly TextBox _mailClient = new();
    private readonly DataGridView _mailGrid = new() { ReadOnly = true, AllowUserToAddRows = false };

    // ---- 存活 tab
    private readonly TextBox _liveIn = new() { Multiline = true, Height = 100 };
    private readonly DataGridView _liveGrid = new() { ReadOnly = true, AllowUserToAddRows = false };

    // ---- ChatGPT tab
    private readonly TextBox _gptIn = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, Height = 120, Font = new Font("Consolas", 9) };
    private readonly TextBox _gptOut = new() { Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, Height = 150, Font = new Font("Consolas", 9) };
    private readonly DataGridView _gptGrid = new() { ReadOnly = true, AllowUserToAddRows = false };
    private readonly CheckBox _rememberGptCredentials = new()
    {
        Text = "记住账号资料、2FA 和 Token（本机加密）",
        AutoSize = true,
        Checked = true,
        Anchor = AnchorStyles.Left,
    };

    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };

    public MainForm()
    {
        Text = "TOTP 工具箱";
        MinimumSize = new Size(760, 560);
        Size = new Size(820, 620);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);

        BuildTabs();
        BuildStatusBar();
        LoadRememberedGptCredentials();

        _digits.Items.AddRange(["6", "8"]);
        _digits.SelectedIndex = 0;
        _algo.Items.AddRange(["SHA1", "SHA256", "SHA512"]);
        _algo.SelectedIndex = 0;

        _cookieFrom.Items.AddRange(["自动识别", "Netscape cookies.txt", "JSON 数组"]);
        _cookieFrom.SelectedIndex = 0;
        _cookieTo.Items.AddRange(["JSON 数组", "Netscape cookies.txt", "Cookie 请求头"]);
        _cookieTo.SelectedIndex = 0;

        // A single timer drives the countdown and refreshes codes when a window
        // rolls over, instead of one timer per tab.
        _tick.Tick += (_, _) => OnTick();
        _tick.Start();
    }

    // ------------------------------------------------------------- layout ----

    private void BuildTabs()
    {
        _tabs.Dock = DockStyle.Fill;
        _tabs.Padding = new Point(14, 6);

        _tabs.TabPages.Add(BuildOtpTab());
        _tabs.TabPages.Add(BuildScanTab());
        _tabs.TabPages.Add(BuildBatchTab());
        _tabs.TabPages.Add(BuildCookieTab());
        _tabs.TabPages.Add(BuildMailTab());
        _tabs.TabPages.Add(BuildLiveTab());
        _tabs.TabPages.Add(BuildChatGptTab());

        // A TabControl starts with SelectedIndex -1, which leaves the first tab
        // unselected: the page area renders blank and UI automation reports the
        // wrong page. Selecting explicitly is what makes the 2FA tab the default.
        _tabs.SelectedIndex = 0;

        Controls.Add(_tabs);
    }

    private void BuildStatusBar()
    {
        _status.Items.Add(_statusText);
        _status.Items.Add(new ToolStripStatusLabel("全部在本机运行") { ForeColor = SystemColors.GrayText });
        Controls.Add(_status);
    }

    private static TabPage Page(string title)
        => new(title) { Padding = new Padding(14), BackColor = SystemColors.Window };

    private static Label Hint(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(0, 0, 0, 10),
    };

    private static TableLayoutPanel CreatePageLayout(TabPage page)
    {
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        void FitLabel(Label label)
        {
            label.MaximumSize = new Size(Math.Max(1, layout.ClientSize.Width - label.Margin.Horizontal), 0);
        }

        layout.ControlAdded += (_, e) =>
        {
            if (e.Control is Label label)
                FitLabel(label);
        };
        layout.ClientSizeChanged += (_, _) =>
        {
            foreach (var label in layout.Controls.OfType<Label>())
                FitLabel(label);
        };

        viewport.Controls.Add(layout);
        page.Controls.Add(viewport);
        return layout;
    }

    private static void AddFullWidth(TableLayoutPanel layout, Control control)
    {
        control.Dock = DockStyle.Fill;
        layout.Controls.Add(control);
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 8) };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Label Caption(string text, int width = 0)
        => new() { Text = text, AutoSize = width == 0, Width = width, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 6, 6, 0) };

    private static Button Action(string text, EventHandler onClick)
    {
        var b = new Button { Text = text, AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
        b.Click += onClick;
        return b;
    }

    private TabPage BuildOtpTab()
    {
        var page = Page("2FA 验证码");
        var stack = CreatePageLayout(page);

        stack.Controls.Add(Hint("RFC 6238 TOTP。密钥只在这台机器上参与计算，不发送到任何服务器。"));

        _secret.Font = new Font("Consolas", 10);
        stack.Controls.Add(Caption("Base32 密钥"));
        AddFullWidth(stack, _secret);

        stack.Controls.Add(Row(
            Caption("位数"), _digits,
            Caption("周期（秒）"), _period,
            Caption("算法"), _algo));

        stack.Controls.Add(Row(Action("生成验证码", (_, _) => RefreshOtp(force: true))));

        _code.Text = "------";
        _code.ForeColor = Color.FromArgb(0x1A, 0x7F, 0x37);
        stack.Controls.Add(Row(_code));

        stack.Controls.Add(Row(_bar, _remaining));

        var copy = Action("复制", (_, _) =>
        {
            if (_code.Text.Length is 6 or 8 && _code.Text != "------")
            {
                Clipboard.SetText(_code.Text);
                SetStatus("已复制到剪贴板");
            }
        });
        stack.Controls.Add(Row(copy));

        return page;
    }

    private TabPage BuildScanTab()
    {
        var page = Page("扫码导入");
        var stack = CreatePageLayout(page);

        stack.Controls.Add(Hint("选择或拖入二维码图片。图片只在内存里解码，不落盘、不外发。"));

        var choose = Action("选择图片…", (_, _) => PickQrImage());
        stack.Controls.Add(Row(choose));

        _scanPreview.AllowDrop = true;
        _scanPreview.DragEnter += (_, e) =>
        {
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy;
        };
        _scanPreview.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) DecodeQrFile(files[0]);
        };
        stack.Controls.Add(Row(_scanPreview));

        _scanCode.Text = "";
        _scanCode.ForeColor = Color.FromArgb(0x1A, 0x7F, 0x37);
        stack.Controls.Add(Row(_scanCode));
        stack.Controls.Add(_scanInfo);

        var copy = Action("复制验证码", (_, _) =>
        {
            if (_scanCode.Text.Length is 6 or 8)
            {
                Clipboard.SetText(_scanCode.Text);
                SetStatus("已复制到剪贴板");
            }
        });
        stack.Controls.Add(Row(copy));

        return page;
    }

    private TabPage BuildBatchTab()
    {
        var page = Page("批量解析");
        var stack = CreatePageLayout(page);

        stack.Controls.Add(Hint("每行一个账号。支持账-密-2FA（单横线或四横线）、otpauth:// 链接及竖线分隔格式。结果只显示账号、打码密钥和验证码。"));
        AddFullWidth(stack, _batchIn);
        stack.Controls.Add(Row(Action("解析", (_, _) => RunBatch())));

        ConfigureGrid(_batchGrid, ("账号", 240), ("密钥", 200), ("验证码", 90), ("剩余", 70));
        _batchGrid.Height = 220;
        AddFullWidth(stack, _batchGrid);

        return page;
    }

    private TabPage BuildCookieTab()
    {
        var page = Page("Cookie 转换");
        var stack = CreatePageLayout(page);

        stack.Controls.Add(Hint("Netscape cookies.txt 与 JSON 数组互转，全部在本机完成。"));
        AddFullWidth(stack, _cookieIn);

        stack.Controls.Add(Row(Caption("源格式"), _cookieFrom, Caption("目标格式"), _cookieTo));
        stack.Controls.Add(Row(Action("转换", (_, _) => RunCookie())));

        _cookieOut.ReadOnly = true;
        AddFullWidth(stack, _cookieOut);

        return page;
    }

    private TabPage BuildMailTab()
    {
        var page = Page("邮件读取");
        var stack = CreatePageLayout(page);

        stack.Controls.Add(Hint("用你自己的 refresh_token 直连 Microsoft Graph，不经过任何第三方。"));
        stack.Controls.Add(Caption("Refresh Token"));
        AddFullWidth(stack, _mailToken);
        _mailClient.Font = new Font("Consolas", 9);
        stack.Controls.Add(Caption("Client ID"));
        AddFullWidth(stack, _mailClient);
        stack.Controls.Add(Row(Action("读取最近 10 封", async (_, _) => await RunMailAsync())));

        ConfigureGrid(_mailGrid, ("发件人", 200), ("主题", 400), ("时间", 130));
        _mailGrid.Height = 220;
        AddFullWidth(stack, _mailGrid);

        return page;
    }

    private TabPage BuildLiveTab()
    {
        var page = Page("账号存活");
        var stack = CreatePageLayout(page);

        stack.Controls.Add(Hint("请求 graph.facebook.com/{uid}/picture 判断状态。灰色占位头像既可能是已注销，也可能是未公开头像的正常账号，所以单独标为“无法判定”。"));
        AddFullWidth(stack, _liveIn);
        stack.Controls.Add(Row(Action("检测", async (_, _) => await RunLiveAsync())));

        ConfigureGrid(_liveGrid, ("UID", 220), ("结果", 120), ("HTTP", 80));
        _liveGrid.Height = 240;
        AddFullWidth(stack, _liveGrid);

        return page;
    }

    private TabPage BuildChatGptTab()
    {
        var page = Page("ChatGPT Token");
        var layout = CreatePageLayout(page);

        layout.Controls.Add(Hint("每行一个账号，格式：账-密-2FA。默认使用浏览器登录；勾选“使用 HTTP 登录”后，会参考 GPT号池通过密码、TOTP 和 PKCE 直接获取 Token。" +
            "浏览器方式可处理邮箱验证码，HTTP 方式遇到邮箱验证时会报告失败。"));

        AddFullWidth(layout, _gptIn);

        var temporaryBrowser = new CheckBox
        {
            Text = "使用临时浏览器",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
        };
        var httpLogin = new CheckBox
        {
            Text = "使用 HTTP 登录（参考 GPT号池）",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
        };
        _rememberGptCredentials.CheckedChanged += (_, _) =>
        {
            if (_rememberGptCredentials.Checked) return;

            try
            {
                DeleteRememberedGptCredentials();
                SetStatus("已关闭本机记忆，并删除保存的账号资料和 Token");
            }
            catch (Exception ex)
            {
                SetStatus($"删除本机保存的数据失败：{ex.Message}");
            }
        };
        var actions = Row();
        actions.Controls.AddRange([
            Action("登录并取 Token", HandleLogin),
            Action("用 refresh_token 续期", HandleRefresh),
            temporaryBrowser,
            httpLogin,
            _rememberGptCredentials,
        ]);
        layout.Controls.Add(actions);

        ConfigureGrid(_gptGrid, ("账号", 210), ("方案", 90), ("过期时间", 140), ("Token", 330));
        _gptGrid.Height = 150;
        AddFullWidth(layout, _gptGrid);

        layout.Controls.Add(Row(
            Action("复制选中 Token", (_, _) => CopySelectedGptToken()),
            Action("导出全部 Token 到文件…", (_, _) => ExportGptTokens())));

        AddFullWidth(layout, _gptOut);
        return page;

        async void HandleLogin(object? sender, EventArgs e)
        {
            var useTemporaryBrowser = temporaryBrowser.Checked;
            var useHttpLogin = httpLogin.Checked;
            using var cancellation = new CancellationTokenSource();
            var closeRequested = false;
            actions.Enabled = false;
            if (useTemporaryBrowser)
                FormClosing += CancelLoginBeforeClose;

            try
            {
                await RunChatGptAsync(useTemporaryBrowser, useHttpLogin, cancellation.Token);
            }
            finally
            {
                FormClosing -= CancelLoginBeforeClose;
                actions.Enabled = true;
                if (closeRequested) Close();
            }

            void CancelLoginBeforeClose(object? sender, FormClosingEventArgs e)
            {
                if (e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true;
                closeRequested = true;
                cancellation.Cancel();
            }
        }

        async void HandleRefresh(object? sender, EventArgs e)
        {
            actions.Enabled = false;
            try { await RunRefreshAsync(); }
            finally { actions.Enabled = true; }
        }
    }

    private static void ConfigureGrid(DataGridView grid, params (string Header, int Width)[] columns)
    {
        grid.Columns.Clear();
        foreach (var (header, width) in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = header,
                FillWeight = width,
                SortMode = DataGridViewColumnSortMode.NotSortable,
            });
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.RowHeadersVisible = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.BackgroundColor = SystemColors.Window;
        grid.BorderStyle = BorderStyle.FixedSingle;
    }

    // -------------------------------------------------------------- actions ----

    private long _currentWindow = -1;

    private void OnTick()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var period = (int)_period.Value;
        var window = now / period;

        if (window != _currentWindow)
        {
            _currentWindow = window;
            if (_secret.Text.Trim().Length > 0) RefreshOtp(force: false);
            if (_scanCode.Text.Length is 6 or 8) RefreshScannedCode(now);
        }

        var left = TotpGenerator.SecondsRemaining(now, period);
        _bar.Maximum = period;
        _bar.Value = Math.Min(left, period);
        _remaining.Text = $"还剩 {left} 秒刷新";
    }

    private void RefreshOtp(bool force)
    {
        var secret = _secret.Text.Trim();
        if (secret.Length == 0) return;

        if (!Base32.TryDecode(secret, out var key))
        {
            _code.Text = "------";
            _code.ForeColor = Color.Firebrick;
            SetStatus("密钥不是合法的 Base32");
            return;
        }

        try
        {
            var digits = int.Parse((string)_digits.SelectedItem!, CultureInfo.InvariantCulture);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _code.Text = TotpGenerator.Generate(key, now, (int)_period.Value, digits, (string)_algo.SelectedItem!);
            _code.ForeColor = Color.FromArgb(0x1A, 0x7F, 0x37);
            _currentWindow = now / (int)_period.Value;
            SetStatus(force ? "已生成验证码" : "验证码已刷新");
        }
        catch (ArgumentOutOfRangeException ex)
        {
            _code.Text = "------";
            SetStatus(ex.Message);
        }
    }

    private OtpAccount? _scanned;
    private string? _scannedUri;

    private void PickQrImage()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择二维码图片",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp|所有文件|*.*",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) DecodeQrFile(dialog.FileName);
    }

    private void DecodeQrFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var result = QrDecoder.Decode(stream);

            _scanPreview.Image?.Dispose();
            _scanPreview.Image = null;
            // Load through memory rather than Image.FromFile: FromFile keeps the
            // file locked for the lifetime of the image, so the user could not
            // delete or move the picture after opening it.
            try { _scanPreview.Image = Image.FromStream(new MemoryStream(File.ReadAllBytes(path))); }
            catch { /* preview is optional */ }

            if (!result.Ok)
            {
                _scanCode.Text = "";
                _scanInfo.Text = "✗ " + result.Error;
                SetStatus("解码失败");
                return;
            }

            var account = OtpAccountParser.ParseUri(result.Text!);
            if (account is null)
            {
                _scanCode.Text = "";
                _scanInfo.Text = "二维码不是 otpauth 链接，原样内容：\n" + result.Text;
                SetStatus("二维码已读出，但不是 2FA 链接");
                return;
            }

            _scanned = account;
            _scannedUri = result.Text;
            RefreshScannedCode(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

            var who = string.Join(" · ", new[] { account.Issuer, account.Account }.Where(s => !string.IsNullOrWhiteSpace(s)));
            _scanInfo.Text = $"{who}\n{account.Algorithm} · {account.Digits} 位 · {account.Period} 秒\n密钥：{Mask(account.Secret)}";
            SetStatus("已识别账号");
        }
        catch (Exception ex)
        {
            _scanCode.Text = "";
            _scanInfo.Text = "✗ " + ex.Message;
            SetStatus("读取图片失败");
        }
    }

    private void RefreshScannedCode(long now)
    {
        if (_scanned is null) return;
        if (!Base32.TryDecode(_scanned.Secret, out var key))
        {
            _scanCode.Text = "";
            return;
        }
        _scanCode.Text = TotpGenerator.Generate(key, now, _scanned.Period, _scanned.Digits, _scanned.Algorithm);
    }

    private void RunBatch()
    {
        _batchGrid.Rows.Clear();
        var accounts = OtpAccountParser.Parse(_batchIn.Text);
        if (accounts.Count == 0)
        {
            SetStatus("没有识别到可用的密钥");
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var a in accounts)
        {
            var ok = Base32.TryDecode(a.Secret, out var key);
            string? code = null;
            if (ok)
            {
                try { code = TotpGenerator.Generate(key, now, a.Period, a.Digits, a.Algorithm); }
                catch (ArgumentOutOfRangeException) { ok = false; }
            }

            _batchGrid.Rows.Add(
                a.Title,
                Mask(a.Secret),
                ok ? code ?? "—" : "—",
                ok ? TotpGenerator.SecondsRemaining(now, a.Period) + "s" : "无效");
        }
        SetStatus($"解析出 {accounts.Count} 个账号");
    }

    private void RunCookie()
    {
        _cookieOut.Text = "";
        var from = _cookieFrom.SelectedIndex switch { 1 => "netscape", 2 => "json", _ => "auto" };
        var to = _cookieTo.SelectedIndex switch { 1 => "netscape", 2 => "header", _ => "json" };

        try
        {
            _cookieOut.Text = CookieConverter.Convert(_cookieIn.Text, from, to);
            SetStatus("转换完成");
        }
        catch (CookieFormatException ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task RunMailAsync()
    {
        _mailGrid.Rows.Clear();
        var token = _mailToken.Text.Trim();
        var client = _mailClient.Text.Trim();
        if (token.Length == 0 || client.Length == 0)
        {
            SetStatus("需要 refresh_token 和配套的 client_id");
            return;
        }

        SetStatus("读取中…");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = client,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = token,
                ["scope"] = "https://graph.microsoft.com/.default offline_access",
            });

            using var tokenResp = await http.PostAsync("https://login.microsoftonline.com/common/oauth2/v2.0/token", form);
            var tokenBody = await tokenResp.Content.ReadAsStringAsync();
            if (!tokenResp.IsSuccessStatusCode)
            {
                SetStatus("换取访问令牌失败：" + Shorten(tokenBody));
                return;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(tokenBody);
            var access = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() : null;
            if (string.IsNullOrEmpty(access))
            {
                SetStatus("令牌响应里没有 access_token");
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://graph.microsoft.com/v1.0/me/messages?$top=10&$select=subject,from,receivedDateTime&$orderby=receivedDateTime desc");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);

            using var mailResp = await http.SendAsync(request);
            var mailBody = await mailResp.Content.ReadAsStringAsync();
            if (!mailResp.IsSuccessStatusCode)
            {
                SetStatus("读取邮件失败：" + Shorten(mailBody));
                return;
            }

            using var mailDoc = System.Text.Json.JsonDocument.Parse(mailBody);
            var count = 0;
            if (mailDoc.RootElement.TryGetProperty("value", out var values))
            {
                foreach (var m in values.EnumerateArray())
                {
                    var subject = m.TryGetProperty("subject", out var s) ? s.GetString() : "";
                    var from = m.TryGetProperty("from", out var f) && f.TryGetProperty("emailAddress", out var ea)
                        && ea.TryGetProperty("address", out var addr) ? addr.GetString() : "";
                    var received = m.TryGetProperty("receivedDateTime", out var r) ? r.GetString() : "";
                    _mailGrid.Rows.Add(from ?? "", subject ?? "", Stamp(received));
                    count++;
                }
            }
            SetStatus($"读取到 {count} 封邮件");
        }
        catch (Exception ex)
        {
            SetStatus("读取失败：" + ex.Message);
        }
    }

    private async Task RunLiveAsync()
    {
        _liveGrid.Rows.Clear();
        var ids = _liveIn.Text
            .Split(['\r', '\n', ',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Distinct()
            .Take(200)
            .ToList();

        if (ids.Count == 0)
        {
            SetStatus("没有可检测的 UID");
            return;
        }

        SetStatus($"检测 {ids.Count} 个 UID…");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var done = 0;

        foreach (var uid in ids)
        {
            string state;
            string status;
            try
            {
                var url = $"https://graph.facebook.com/{Uri.EscapeDataString(uid)}/picture?type=normal&redirect=false";
                using var resp = await http.GetAsync(url);
                var body = await resp.Content.ReadAsStringAsync();
                status = ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture);

                var silhouette = body.Contains("\"is_silhouette\":true", StringComparison.OrdinalIgnoreCase);
                state = (int)resp.StatusCode is 400 or 404 ? "不存在"
                    : !resp.IsSuccessStatusCode ? "请求失败"
                    : silhouette ? "无法判定"
                    : "存活";
            }
            catch (Exception ex)
            {
                state = "请求失败";
                status = ex.GetType().Name;
            }

            var row = _liveGrid.Rows[_liveGrid.Rows.Add(uid, state, status)];
            row.DefaultCellStyle.ForeColor = state switch
            {
                "存活" => Color.FromArgb(0x1A, 0x7F, 0x37),
                "无法判定" => Color.FromArgb(0x9A, 0x67, 0x00),
                _ => Color.Firebrick,
            };

            done++;
            SetStatus($"检测中… {done}/{ids.Count}");
        }

        SetStatus($"完成，共 {ids.Count} 个");
    }

    private static string Mask(string secret)
        => secret.Length <= 8 ? new string('*', secret.Length) : $"{secret[..4]}{new string('*', secret.Length - 8)}{secret[^4..]}";

    /// <summary>
    /// Turns an ISO timestamp into a fixed-width "yyyy-MM-dd HH:mm" cell.
    /// Slicing a short string with [..19] would throw, so the length is checked.
    /// </summary>
    private static string Stamp(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        var text = iso.Replace('T', ' ');
        return text.Length >= 16 ? text[..16] : text;
    }

    private static string Shorten(string text)
        => text.Length <= 160 ? text : text[..160] + "…";

    private void SetStatus(string text) => _statusText.Text = text;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tick.Dispose();
            _scanPreview.Image?.Dispose();
        }
        base.Dispose(disposing);
    }
}
