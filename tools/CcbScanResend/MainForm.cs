using System.Drawing;
using System.Windows.Forms;

namespace CcbScanResend;

internal sealed class MainForm : Form
{
    private const string ApiBaseUrl = "http://192.168.210.213:8080";

    private readonly WcsApiClient _api = new(ApiBaseUrl);
    private readonly BarcodeKeyboardHook _hook = new();
    private readonly System.Windows.Forms.Timer _scanTimer = new() { Interval = 60 };
    private readonly HashSet<long> _skipped = new();
    private readonly Dictionary<string, long> _reportedCodes = new();

    private readonly Label _info = new();
    private readonly TextBox _scanBox = new();
    private readonly RichTextBox _log = new();

    private TargetInfo? _target;
    private long _nextId;
    private bool _busy;

    public MainForm()
    {
        Text = "CCB 扫码补发工具（61站群，全局接收）";
        ClientSize = new Size(764, 500);
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        MinimumSize = new Size(640, 420);

        _info.Location = new Point(12, 10);
        _info.Size = new Size(740, 42);
        _info.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _info.Font = new Font("Microsoft YaHei", 10F, FontStyle.Bold);
        Controls.Add(_info);

        _scanBox.Location = new Point(12, 55);
        _scanBox.Size = new Size(740, 30);
        _scanBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _scanBox.Font = new Font("Consolas", 14F);
        _scanBox.ReadOnly = true;
        _scanBox.BackColor = Color.White;
        Controls.Add(_scanBox);

        var skipButton = new Button
        {
            Text = "跳过当前记录",
            Location = new Point(12, 92),
            Size = new Size(120, 28)
        };
        skipButton.Click += SkipButton_Click;
        Controls.Add(skipButton);

        var reloadButton = new Button
        {
            Text = "重新加载目标",
            Location = new Point(140, 92),
            Size = new Size(120, 28)
        };
        reloadButton.Click += async (_, _) =>
        {
            try
            {
                await FindTargetAsync();
                Log("已重新加载补发目标");
            }
            catch (Exception ex)
            {
                Log("重新加载补发目标失败：" + ex.Message);
            }
        };
        Controls.Add(reloadButton);

        _log.Location = new Point(12, 128);
        _log.Size = new Size(740, 360);
        _log.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _log.ReadOnly = true;
        _log.BackColor = Color.White;
        _log.Font = new Font("Microsoft YaHei", 9F);
        Controls.Add(_log);

        Shown += MainForm_Shown;
        FormClosed += MainForm_FormClosed;

        _hook.Barcode += code => BeginInvoke(new Action(() =>
        {
            _scanBox.Text = code;
            _ = SubmitCodeAsync(code);
        }));

        _scanTimer.Tick += (_, _) =>
        {
            string? code = _hook.TakeIdle(200);
            if (!string.IsNullOrEmpty(code))
            {
                _scanBox.Text = code;
                _ = SubmitCodeAsync(code);
            }
        };
        _scanTimer.Start();
    }

    private async void MainForm_Shown(object? sender, EventArgs e)
    {
        try
        {
            await FindTargetAsync();
        }
        catch (Exception ex)
        {
            Log("加载补发目标失败：" + ex.Message);
        }

        Log(_hook.IsInstalled
            ? "全局键盘接收已启用：CCB 扫码器在本机任意窗口下扫码（无需回车）即自动补发"
            : "全局键盘钩子安装失败，请重启工具或检查系统权限");
        Log("目标托盘按 61 站群台账自动选取；扫错可重扫，WMS 已确认的箱可点“跳过当前记录”");
    }

    private void MainForm_FormClosed(object? sender, FormClosedEventArgs e)
    {
        _scanTimer.Stop();
        _scanTimer.Dispose();
        _hook.Dispose();
    }

    private void SkipButton_Click(object? sender, EventArgs e)
    {
        if (_nextId <= 0)
        {
            Log("当前没有可跳过的记录");
            return;
        }

        _skipped.Add(_nextId);
        Log($"记录 {_nextId} 已在本次工具会话中跳过");
        _ = RefreshTargetSafeAsync();
    }

    private async Task FindTargetAsync()
    {
        _reportedCodes.Clear();

        PagedResult<LedgerRow> ledger = await _api.GetAsync<PagedResult<LedgerRow>>(
            "/api/destack-quantity?wmsreportsuccess=0&page=1&size=100");

        LedgerRow? row = ledger.Items
            .Where(x => x.Stationno >= 6100 && x.Stationno <= 6199)
            .OrderByDescending(x => x.Id)
            .FirstOrDefault();

        if (row == null)
        {
            _target = null;
            _nextId = 0;
            _info.Text = "当前没有待补发的托盘（61 站群台账均已上报完成）";
            return;
        }

        TaskInfo task = await _api.GetAsync<TaskInfo>($"/api/task/{row.Taskid}");
        _target = new TargetInfo(row.Palletno ?? string.Empty, row.Taskid, row.Stationno, task.Wmsoutboundtaskid);

        PagedResult<ScanRow> scans = await _api.GetAsync<PagedResult<ScanRow>>(
            $"/api/scan/records?keyword={Uri.EscapeDataString(row.Palletno ?? string.Empty)}&page=1&size=100");

        foreach (ScanRow scan in scans.Items)
        {
            if (scan.Processstatus is "发送成功" or "补发成功"
                && !string.IsNullOrWhiteSpace(scan.Tracecode)
                && scan.Tracecode != "0")
            {
                _reportedCodes[scan.Tracecode!] = scan.Id;
            }
        }

        List<ScanRow> pending = scans.Items
            .Where(x => (x.Recognitionstatus == "NG" || x.Processstatus == "不合格")
                && x.Processstatus is not ("发送成功" or "补发成功" or "已补录" or "待上报")
                && (x.Processmessage == null || !x.Processmessage.Contains("人工补发"))
                && !_skipped.Contains(x.Id))
            .OrderBy(x => x.Id)
            .ToList();

        _nextId = pending.Count > 0 ? pending[0].Id : 0;
        string state = pending.Count > 0
            ? $"待补发 {pending.Count} 条，下一条记录 {_nextId}"
            : "没有不合格记录待补发";
        _info.Text = $"托盘 {row.Palletno}（站群 {row.Stationno}，检验任务 {row.Taskid}，WMS任务 {task.Wmsoutboundtaskid}）{state}";
    }

    private async Task SubmitCodeAsync(string code)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            // 每次扫码前先刷新目标，避免换托盘后仍用旧目标。
            await FindTargetAsync();
            if (_target == null)
            {
                Log($"没有找到需要补发的托盘记录，已忽略扫码：{code}");
                return;
            }

            if (_nextId <= 0)
            {
                Log($"托盘 {_target.PalletNo} 没有找到需要补发的记录，已忽略扫码：{code}");
                return;
            }

            // 本地判重：已上报成功的箱码不能再打 WMS，否则必然返回 409 重复。
            if (_reportedCodes.TryGetValue(code, out long reportedRecordId))
            {
                Log($"监管码 {code} 已在本托上报成功（记录 {reportedRecordId}），请扫未上报的箱");
                return;
            }

            try
            {
                PagedResult<ScanRow> others = await _api.GetAsync<PagedResult<ScanRow>>(
                    $"/api/scan/records?keyword={Uri.EscapeDataString(code)}&page=1&size=100");
                ScanRow? duplicate = others.Items.FirstOrDefault(x =>
                    x.Tracecode == code && x.Processstatus is "发送成功" or "补发成功");
                if (duplicate != null)
                {
                    Log($"监管码 {code} 已在托盘 {duplicate.Palletno} 上报成功（记录 {duplicate.Id}），请扫未上报的箱");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log("本地判重查询失败，继续提交 WMS：" + ex.Message);
            }

            if (_target.WmsTaskId <= 0)
            {
                Log($"托盘 {_target.PalletNo} 缺少 WMS 出库任务号，已忽略扫码：{code}");
                return;
            }

            long recordId = _nextId;
            ResendResult result = await _api.ResendAsync(recordId, _target.WmsTaskId, code);
            if (result.Success)
            {
                Log($"记录 {recordId} 补发成功：{code} -> {result.Message}");
            }
            else
            {
                Log($"记录 {recordId} 补发失败（{result.Code}）：箱码 {code}，{result.Message}");
            }
        }
        catch (Exception ex)
        {
            Log($"扫码处理异常：{code}，{ex.Message}");
        }
        finally
        {
            _busy = false;
            // 不管补发成功、失败还是被忽略，扫码结束后都自动重新加载目标。
            await RefreshTargetSafeAsync();
        }
    }

    private async Task RefreshTargetSafeAsync()
    {
        try
        {
            await FindTargetAsync();
        }
        catch (Exception ex)
        {
            Log("重新加载补发目标失败：" + ex.Message);
        }
    }

    private void Log(string text)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => Log(text)));
            return;
        }

        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}\r\n");
        _log.ScrollToCaret();
    }
}
