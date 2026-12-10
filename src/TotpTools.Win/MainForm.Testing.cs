using TotpTools.OpenAi;

namespace TotpTools.Win;

/// <summary>
/// Test-only accessors used by <see cref="SelfTest"/>. These expose the real
/// controls and the real action methods so the self test exercises the same
/// code path a click does. They exist only to make that possible; nothing here
/// changes behaviour.
///
/// Everything is a method rather than a property because the WinForms analyzer
/// treats settable properties on a Form as designer-serialised state (WFO1000).
/// </summary>
public sealed partial class MainForm
{
    internal TabControl TestTabs => _tabs;

    internal void TestSelectTab(int index) => _tabs.SelectedIndex = index;

    // ---- 2FA
    internal void TestSetOtp(string secret, string digits, int period, string algorithm)
    {
        _secret.Text = secret;
        _digits.SelectedItem = digits;
        _period.Value = period;
        _algo.SelectedItem = algorithm;
    }

    internal string TestCode() => _code.Text;
    internal int TestBarValue() => _bar.Value;
    internal int TestBarMax() => _bar.Maximum;
    internal void TestRefreshOtp() => RefreshOtp(force: true);
    internal void TestTick() => OnTick();

    // ---- batch
    internal void TestRunBatch(string input)
    {
        _batchIn.Text = input;
        RunBatch();
    }

    internal List<string[]> TestBatchRows() => ReadRows(_batchGrid);

    // ---- cookie
    internal void TestRunCookie(string input, string from, string to)
    {
        _cookieIn.Text = input;
        _cookieFrom.SelectedIndex = from switch { "netscape" => 1, "json" => 2, _ => 0 };
        _cookieTo.SelectedIndex = to switch { "netscape" => 1, "header" => 2, _ => 0 };
        RunCookie();
    }

    internal string TestCookieOutput() => _cookieOut.Text;

    // ---- scan
    internal void TestDecodeQrFile(string path) => DecodeQrFile(path);
    internal string TestScanCode() => _scanCode.Text;
    internal string TestScanInfo() => _scanInfo.Text;

    // ---- mail
    /// <summary>
    /// Mirrors the guard at the top of RunMailAsync, so a test can assert that an
    /// empty form never reaches the network.
    /// </summary>
    internal bool TestMailReady(string token, string client)
    {
        _mailToken.Text = token;
        _mailClient.Text = client;
        return _mailToken.Text.Trim().Length > 0 && _mailClient.Text.Trim().Length > 0;
    }

    // ---- live
    internal void TestRunLive(string ids)
    {
        _liveIn.Text = ids;

        // RunLiveAsync awaits HttpClient, and those continuations are posted back
        // to the WinForms synchronisation context, which only drains when a
        // message loop runs. Blocking on the task would deadlock, so pump the
        // queue the way Application.Run does. The overall cap stops a hung
        // network call from freezing the self test.
        var task = RunLiveAsync();
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }

        if (!task.IsCompleted)
            throw new TimeoutException("RunLiveAsync did not finish within 120 s");

        task.GetAwaiter().GetResult();
    }

    internal List<string[]> TestLiveRows() => ReadRows(_liveGrid);

    // ---- ChatGPT token tab

    /// <summary>Runs the tab's own empty-input path and reports what the grid holds.</summary>
    internal void TestGptBlank() => RunChatGptBlank();

    internal int TestGptRowCount() => _gptRows.Count;

    internal string TestGptStatus() => _statusText.Text ?? "";

    internal List<string[]> TestGptRows() => ReadRows(_gptGrid);

    internal (bool Fits, bool LastReachable, string Detail) TestTabLayout()
    {
        var page = _tabs.SelectedTab!;
        var viewport = (ScrollableControl)page.Controls[0];
        var content = viewport.Controls[0] is TableLayoutPanel table ? table.Controls : viewport.Controls;
        var fullWidth = _tabs.SelectedIndex switch
        {
            0 => new Control[] { _secret },
            2 => [_batchIn, _batchGrid],
            3 => [_cookieIn, _cookieOut],
            4 => [_mailToken, _mailClient, _mailGrid],
            5 => [_liveIn, _liveGrid],
            6 => [_gptIn, _gptGrid, _gptOut],
            _ => [],
        };

        viewport.AutoScrollPosition = Point.Empty;
        var available = viewport.ClientSize.Width;
        var widths = fullWidth.Select(control => control.Width).ToArray();
        var gridFits = fullWidth.OfType<DataGridView>().All(grid =>
            grid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible) <= grid.ClientSize.Width);
        var fits = widths.All(width => Math.Abs(width - available) <= 12)
            && !viewport.HorizontalScroll.Visible && gridFits;

        var last = content[content.Count - 1];
        viewport.ScrollControlIntoView(last);
        var bounds = viewport.RectangleToClient(last.RectangleToScreen(last.ClientRectangle));
        var lastReachable = bounds.Bottom <= viewport.ClientSize.Height;
        return (fits, lastReachable, $"available={available}; widths={string.Join(",", widths)}; gridFits={gridFits}; scrollY={viewport.AutoScrollPosition.Y}");
    }

    /// <summary>Feeds one line through the tab's parse step only; no network.</summary>
    internal void TestGptParseOnly(string line) => RunChatGptParse(line);

    /// <summary>The refresh path, which needs no browser and no human.</summary>
    internal void TestGptRefresh(string refreshToken)
    {
        _gptIn.Text = refreshToken;
        var task = RunRefreshAsync();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
        if (!task.IsCompleted) throw new TimeoutException("RunRefreshAsync 超时");
        task.GetAwaiter().GetResult();
    }

    private static List<string[]> ReadRows(DataGridView grid)
    {
        var rows = new List<string[]>();
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (row.IsNewRow) continue;
            rows.Add([.. row.Cells.Cast<DataGridViewCell>().Select(c => c.Value?.ToString() ?? "")]);
        }
        return rows;
    }
}
