using System.Runtime.InteropServices;
using System.Text;
using TotpTools.OpenAi;
using TotpTools.Totp;

namespace TotpTools.Win;

/// <summary>
/// Drives every tab of a real MainForm and reports pass/fail. Invoked with
/// --selftest so the checks run inside the actual application process against
/// the actual controls, which is the only way to prove the UI wiring works:
/// UI Automation cannot see a WinForms TabControl's hidden tabs, and reaching
/// into another process by reflection is not possible.
///
/// The app is a WinExe, so it has no console of its own; the report is attached
/// to the calling console when there is one and always written to a file.
///
/// This is a developer switch, not a user feature.
/// </summary>
internal static class SelfTest
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] private static extern bool AllocConsole();
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();

    private const uint AttachParentProcess = 0xFFFFFFFF;

    private static int _failures;
    private static int _checks;
    private static readonly StringBuilder Report = new();
    private static StreamWriter? _file;

    public static int Run()
    {
        // A WinExe starts with no console. Borrow the caller's so the report is
        // visible in a terminal, and keep a file copy either way.
        var attached = AttachConsole(AttachParentProcess);
        if (attached)
        {
            // Rebind the standard handles to the borrowed console.
            var stdout = Console.OpenStandardOutput();
            var writer = new StreamWriter(stdout) { AutoFlush = true };
            Console.SetOut(writer);
        }

        var logPath = Path.Combine(AppContext.BaseDirectory, "selftest.log");
        _file = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };

        try
        {
            var code = 1;
            var thread = new Thread(() =>
            {
                ApplicationConfiguration.Initialize();
                using var form = new MainForm();
                code = RunAll(form);
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join(TimeSpan.FromMinutes(5));

            Write("");
            Write(code == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
            Write($"log: {logPath}");
            return code;
        }
        finally
        {
            _file.Dispose();
            if (attached) FreeConsole();
        }
    }

    private static void Write(string line)
    {
        Report.AppendLine(line);
        try { Console.WriteLine(line); } catch (IOException) { /* no console */ }
        _file?.WriteLine(line);
    }

    private static void Check(string area, string what, bool ok, string detail = "")
    {
        _checks++;
        if (!ok) _failures++;
        Write($"{(ok ? "PASS" : "FAIL")}  [{area}] {what}{(detail.Length > 0 ? "  -> " + detail : "")}");
    }

    /// <summary>The code for the window that is current right now.</summary>
    private static string Now(byte[] key, int digits = 6, int period = 30, string algo = "SHA1")
        => TotpGenerator.Generate(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / period * period, period, digits, algo);

    private static int RunAll(MainForm form)
    {
        // RFC 6238's key is the ASCII string 12345678901234567890.
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        var rfcSecret = Base32.Encode(key);
        Write($"RFC secret (base32): {rfcSecret}");

        // ---------------------------------------------------------- structure
        var tabs = form.TestTabs;
        Check("窗体", "七个标签页都已建立", tabs.TabPages.Count == 7, $"count={tabs.TabPages.Count}");
        Check("窗体", "默认选中第一个标签页", tabs.SelectedIndex == 0, $"selected={tabs.SelectedIndex}");
        Check("窗体", "标签页标题正确",
            string.Join("|", tabs.TabPages.Cast<TabPage>().Select(p => p.Text))
            == "2FA 验证码|扫码导入|批量解析|Cookie 转换|邮件读取|账号存活|ChatGPT Token",
            string.Join(" | ", tabs.TabPages.Cast<TabPage>().Select(p => p.Text)));

        // ---------------------------------------------------------------- 2FA
        try
        {
            form.TestSelectTab(0);

            form.TestSetOtp(rfcSecret, "6", 30, "SHA1");
            form.TestRefreshOtp();
            Check("2FA", "生成 6 位验证码", form.TestCode() == Now(key),
                $"shown={form.TestCode()} expected={Now(key)}");

            form.TestSetOtp("not!valid!", "6", 30, "SHA1");
            form.TestRefreshOtp();
            Check("2FA", "拒绝非 Base32 密钥", form.TestCode() == "------", form.TestCode());

            form.TestSetOtp(rfcSecret, "8", 30, "SHA1");
            form.TestRefreshOtp();
            Check("2FA", "8 位模式", form.TestCode() == Now(key, digits: 8),
                $"shown={form.TestCode()} expected={Now(key, digits: 8)}");

            form.TestSetOtp(rfcSecret, "6", 60, "SHA256");
            form.TestRefreshOtp();
            Check("2FA", "SHA256 + 60 秒周期", form.TestCode() == Now(key, period: 60, algo: "SHA256"),
                $"shown={form.TestCode()} expected={Now(key, period: 60, algo: "SHA256")}");

            form.TestSetOtp(rfcSecret, "6", 30, "SHA1");
            form.TestRefreshOtp();
            form.TestTick();
            Check("2FA", "倒计时进度条在周期范围内",
                form.TestBarValue() >= 0 && form.TestBarValue() <= form.TestBarMax() && form.TestBarMax() == 30,
                $"value={form.TestBarValue()} max={form.TestBarMax()}");
        }
        catch (Exception ex) { Check("2FA", "崩溃", false, ex.ToString()); }

        // ---------------------------------------------------------------- 批量
        try
        {
            form.TestSelectTab(2);

            form.TestRunBatch($"me@example.com|pw|{rfcSecret}|other@example.com|mp");
            var rows = form.TestBatchRows();
            Check("批量", "解析出 1 行", rows.Count == 1, $"rows={rows.Count}");
            if (rows.Count == 1)
            {
                Check("批量", "密钥已打码", rows[0][1].Contains('*'), rows[0][1]);
                Check("批量", "行内有验证码",
                    rows[0][2].Length is 6 or 8 && rows[0][2].All(char.IsDigit), rows[0][2]);
            }

            form.TestRunBatch("me@example.com|JBSWY3DP|other");
            Check("批量", "拒绝无标注的短字段", form.TestBatchRows().Count == 0,
                $"rows={form.TestBatchRows().Count}");

            form.TestRunBatch("me@example.com|2FA|JBSWY3DP");
            Check("批量", "接受标注过的短密钥", form.TestBatchRows().Count == 1,
                $"rows={form.TestBatchRows().Count}");

            form.TestRunBatch($"otpauth://totp/Uri:uri@example.com?secret={rfcSecret}");
            Check("批量", "接受 otpauth 链接", form.TestBatchRows().Count == 1,
                $"rows={form.TestBatchRows().Count}");

            foreach (var separator in new[] { "----", "-" })
            {
                const string email = "test-user@example.com";
                var before = Now(key);
                form.TestRunBatch($"{email}{separator}p@ss-$word{separator}{rfcSecret}");
                var parsedRows = form.TestBatchRows();
                Check("批量", $"支持 {separator} 分隔的账密行，显示账号、打码密钥和验证码",
                    parsedRows.Count == 1 && parsedRows[0][0] == email
                    && parsedRows[0][1].Contains('*') && !parsedRows[0][1].Contains(rfcSecret)
                    && (parsedRows[0][2] == before || parsedRows[0][2] == Now(key)),
                    $"rows={parsedRows.Count}");
            }

            form.TestRunBatch($"test-user@example.com----{rfcSecret}----bad-secret!");
            Check("批量", "拒绝无效的 2FA 字段，且不会把密码当作密钥", form.TestBatchRows().Count == 0);
        }
        catch (Exception ex) { Check("批量", "崩溃", false, ex.ToString()); }

        // -------------------------------------------------------------- Cookie
        try
        {
            form.TestSelectTab(3);
            const string netscape = ".example.com\tTRUE\t/\tTRUE\t1800000000\tsid\tv1";

            form.TestRunCookie(netscape, "netscape", "json");
            var json = form.TestCookieOutput();
            Check("Cookie", "Netscape -> JSON", json.TrimStart().StartsWith("["),
                json.Length > 80 ? json[..80] + "…" : json);

            form.TestRunCookie(json, "json", "netscape");
            var back = form.TestCookieOutput();
            Check("Cookie", "JSON -> Netscape 往返", back.Contains(".example.com\tTRUE"),
                back.Length > 80 ? back[..80] + "…" : back);

            form.TestRunCookie(netscape, "netscape", "header");
            Check("Cookie", "Netscape -> Cookie 请求头",
                form.TestCookieOutput() == "Cookie: sid=v1", form.TestCookieOutput());

            form.TestRunCookie(netscape, "netscape", "netscape");
            Check("Cookie", "源与目标相同会报错", form.TestCookieOutput().Length == 0,
                form.TestCookieOutput());
        }
        catch (Exception ex) { Check("Cookie", "崩溃", false, ex.ToString()); }

        // ---------------------------------------------------------------- 扫码
        try
        {
            form.TestSelectTab(1);

            var img = Path.Combine(Path.GetTempPath(), "totp-selftest-qr.png");
            Write($"  · 生成二维码图片 -> {img}");
            File.WriteAllBytes(img, TestImages.QrPng(
                $"otpauth://totp/SelfTest:selftest@example.com?secret={rfcSecret}"));
            Write("  · 二维码已写入，开始解码");
            form.TestDecodeQrFile(img);
            Write("  · 解码返回");
            Check("扫码", "解出二维码并出码", form.TestScanCode() == Now(key),
                $"shown={form.TestScanCode()} expected={Now(key)}");
            Check("扫码", "识别出账号", form.TestScanInfo().Contains("selftest@example.com"),
                form.TestScanInfo().Replace('\n', ' '));
            File.Delete(img);

            var blank = Path.Combine(Path.GetTempPath(), "totp-selftest-blank.png");
            File.WriteAllBytes(blank, TestImages.BlankPng());
            form.TestDecodeQrFile(blank);
            Check("扫码", "无码图给出提示而不是崩溃",
                form.TestScanInfo().Contains("没有找到二维码"), form.TestScanInfo());
            File.Delete(blank);

            var plain = Path.Combine(Path.GetTempPath(), "totp-selftest-plain.png");
            File.WriteAllBytes(plain, TestImages.QrPng("https://example.com/not-a-2fa-code"));
            form.TestDecodeQrFile(plain);
            Check("扫码", "非 2FA 内容原样报告", form.TestScanInfo().Contains("不是 otpauth"),
                form.TestScanInfo());
            File.Delete(plain);
        }
        catch (Exception ex) { Check("扫码", "崩溃", false, ex.ToString()); }

        // ---------------------------------------------------------------- 邮件
        try
        {
            form.TestSelectTab(4);
            Check("邮件", "空输入会被拒绝（不发起请求）",
                form.TestMailReady("", "") == false, "requires both fields");
            Check("邮件", "只填令牌也会被拒绝",
                form.TestMailReady("token", "") == false, "client id still missing");
            Check("邮件", "两项齐全才放行",
                form.TestMailReady("token", "client") == true, "both present");
        }
        catch (Exception ex) { Check("邮件", "崩溃", false, ex.ToString()); }

        // ---------------------------------------------------------------- 存活
        try
        {
            form.TestSelectTab(5);
            form.TestRunLive("20531316728\n4\n999999999999999");
            var rows = form.TestLiveRows();
            var flat = string.Join(" ; ", rows.Select(r => string.Join("/", r)));
            Check("存活", "三行结果", rows.Count == 3, $"rows={rows.Count} :: {flat}");
            Check("存活", "存活账号判定为存活", flat.Contains("存活"), flat);
            Check("存活", "隐藏头像判定为无法判定", flat.Contains("无法判定"), flat);
            Check("存活", "不存在的 UID 判定为不存在", flat.Contains("不存在"), flat);
        }
        catch (Exception ex) { Check("存活", "崩溃", false, ex.ToString()); }

        // ------------------------------------------------------------- ChatGPT
        try
        {
            // The real parse path the tab uses on every line it is given.
            var parsed = CredentialLine.TryParse(
                $"me@example.com-pa-ss-1-{rfcSecret}", out var account, out var parseError);
            Check("Token", "解析账-密-2FA", parsed, parseError);
            Check("Token", "密码里的横线没有被吃掉", parsed && account.Password == "pa-ss-1");
            Check("Token", "取出 2FA 密钥", parsed && account.TotpSecret == rfcSecret);

            form.TestSelectTab(6);
            Check("Token", "第七个标签页是 ChatGPT Token", form.TestTabs.SelectedTab?.Text == "ChatGPT Token",
                form.TestTabs.SelectedTab?.Text ?? "(none)");

            void CheckAllTabLayouts(string window)
            {
                for (var index = 0; index < form.TestTabs.TabCount; index++)
                {
                    form.TestSelectTab(index);
                    var (fits, lastReachable, detail) = form.TestTabLayout();
                    Check("布局", $"{form.TestTabs.SelectedTab!.Text} {window} {form.Width}×{form.Height}",
                        fits && lastReachable, detail);
                }
            }

            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            try
            {
                foreach (var size in new[] { new Size(1140, 795), form.MinimumSize, new Size(1920, 1020) })
                {
                    form.Size = size;
                    CheckAllTabLayouts("调整尺寸");
                }

                form.Size = form.MinimumSize;
                form.WindowState = FormWindowState.Maximized;
                Application.DoEvents();
                CheckAllTabLayouts("最大化");

                form.WindowState = FormWindowState.Normal;
                Application.DoEvents();
                Check("布局", "还原到最大化前的窗口尺寸", form.Size == form.MinimumSize,
                    $"size={form.Size}; minimum={form.MinimumSize}");
                CheckAllTabLayouts("还原");
            }
            finally
            {
                form.Hide();
            }

            // The empty-input guard: no accounts must not open a browser.
            form.TestGptBlank();
            Check("Token", "空输入被拒绝且不启动浏览器", form.TestGptRowCount() == 0,
                $"rows={form.TestGptRowCount()}");

            // A line with no password has to be reported, not silently skipped.
            form.TestGptParseOnly("justanemail");
            Check("Token", "无法解析的行会报错", form.TestGptStatus().Length > 0, form.TestGptStatus());

            // A refresh token that is obviously bogus must fail without hanging.
            form.TestGptRefresh("rt_this_is_not_a_real_token");
            var rows = form.TestGptRows();
            Check("Token", "无效 refresh_token 报失败而不是卡住", rows.Count == 1, $"rows={rows.Count}");
            Check("Token", "失败行标成失败", rows.Count == 1 && rows[0][1] == "失败",
                rows.Count == 1 ? string.Join("/", rows[0]) : "(none)");
        }
        catch (Exception ex) { Check("Token", "崩溃", false, ex.ToString()); }

        Write("");
        Write($"checks: {_checks}, passed: {_checks - _failures}, failed: {_failures}");
        return _failures == 0 ? 0 : 1;
    }
}
