using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace ScanGun;

/// <summary>扫码枪补发程序主界面：多枪状态、模式/托盘进度、扫码补发和运行日志。</summary>
internal sealed class MainForm : Form
{
    // 同一台枪连续读到相同条码时，1.5 秒内只提交一次，避免扫码枪重复上送。
    private const int DedupMilliseconds = 1500;

    private readonly ScanGunConfig _config;
    private WcsGunClient _client;
    private readonly BindingList<ScannerRow> _rows = new();
    private readonly List<ScannerRuntime> _runtimes = new();
    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 1000 };

    private readonly TextBox _urlBox = new();
    private readonly Label _statusLabel = new();
    private readonly DataGridView _grid = new();
    private readonly RichTextBox _log = new();

    private bool _polling;
    private DateTime _lastPollAt = DateTime.MinValue;

    public MainForm()
    {
        _config = ConfigStore.Load();
        _client = CreateClient(_config.WcsBaseUrl, out string? clientError);

        Text = "WCS 扫码枪补发程序";
        ClientSize = new Size(1120, 720);
        MinimumSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei", 9F);

        BuildUi();
        RebuildRuntimes();

        if (!string.IsNullOrEmpty(clientError))
        {
            Log("系统", "WCS 地址无效，已使用默认地址：" + clientError, Color.Firebrick);
        }

        _pollTimer.Tick += async (_, _) => await PollAllAsync();
        _pollTimer.Start();
    }

    private static WcsGunClient CreateClient(string baseUrl, out string? error)
    {
        error = null;
        try
        {
            return new WcsGunClient(baseUrl);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return new WcsGunClient("http://127.0.0.1:8080");
        }
    }

    private void BuildUi()
    {
        Panel topPanel = new()
        {
            Dock = DockStyle.Top,
            Height = 48,
            BackColor = Color.FromArgb(248, 250, 252)
        };

        Label urlLabel = new()
        {
            Text = "WCS 地址",
            Location = new Point(12, 16),
            AutoSize = true
        };
        _urlBox.Text = _config.WcsBaseUrl;
        _urlBox.Location = new Point(78, 12);
        _urlBox.Size = new Size(280, 25);

        Button saveUrlButton = new()
        {
            Text = "保存地址",
            Location = new Point(366, 11),
            Size = new Size(84, 27)
        };
        saveUrlButton.Click += (_, _) => SaveWcsUrl();

        Button configButton = new()
        {
            Text = "配置扫码枪",
            Location = new Point(458, 11),
            Size = new Size(96, 27)
        };
        configButton.Click += (_, _) => OpenScannerConfig();

        Button openAllButton = new()
        {
            Text = "打开全部",
            Location = new Point(562, 11),
            Size = new Size(84, 27)
        };
        openAllButton.Click += (_, _) => OpenAll();

        Button closeAllButton = new()
        {
            Text = "关闭全部",
            Location = new Point(654, 11),
            Size = new Size(84, 27)
        };
        closeAllButton.Click += (_, _) => CloseAll();

        _statusLabel.Text = "WCS 未连接";
        _statusLabel.Location = new Point(752, 16);
        _statusLabel.AutoSize = true;
        _statusLabel.ForeColor = Color.DimGray;

        topPanel.Controls.Add(urlLabel);
        topPanel.Controls.Add(_urlBox);
        topPanel.Controls.Add(saveUrlButton);
        topPanel.Controls.Add(configButton);
        topPanel.Controls.Add(openAllButton);
        topPanel.Controls.Add(closeAllButton);
        topPanel.Controls.Add(_statusLabel);

        BuildGrid();

        GroupBox logGroup = new()
        {
            Text = "运行日志",
            Dock = DockStyle.Bottom,
            Height = 230,
            Padding = new Padding(8)
        };
        _log.Dock = DockStyle.Fill;
        _log.ReadOnly = true;
        _log.BackColor = Color.White;
        _log.Font = new Font("Microsoft YaHei", 9F);
        _log.BorderStyle = BorderStyle.None;
        logGroup.Controls.Add(_log);

        Controls.Add(_grid);
        Controls.Add(logGroup);
        Controls.Add(topPanel);
    }

    private void BuildGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.AutoGenerateColumns = false;
        _grid.DataSource = _rows;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.BackgroundColor = Color.White;
        _grid.GridColor = Color.FromArgb(226, 232, 240);
        _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Microsoft YaHei", 9F, FontStyle.Bold);

        AddColumn("名称", nameof(ScannerRow.Name), 110);
        AddColumn("站群", nameof(ScannerRow.StationGroup), 55);
        AddColumn("串口", nameof(ScannerRow.PortName), 70);
        AddColumn("串口状态", nameof(ScannerRow.PortStatus), 85);
        AddColumn("模式", nameof(ScannerRow.Mode), 110);
        AddColumn("当前托盘", nameof(ScannerRow.PalletNo), 95);
        AddColumn("计划/已扫", nameof(ScannerRow.Progress), 85);
        AddColumn("待补发", nameof(ScannerRow.PendingNg), 65);
        AddColumn("最近扫码", nameof(ScannerRow.LastCode), 150);
        DataGridViewTextBoxColumn resultColumn = AddColumn("最近结果", nameof(ScannerRow.LastResult), 100);
        resultColumn.FillWeight = 220;
    }

    private DataGridViewTextBoxColumn AddColumn(string header, string property, int fillWeight)
    {
        DataGridViewTextBoxColumn column = new()
        {
            HeaderText = header,
            DataPropertyName = property,
            FillWeight = fillWeight,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        _grid.Columns.Add(column);
        return column;
    }

    private void RebuildRuntimes()
    {
        foreach (ScannerRuntime runtime in _runtimes)
        {
            runtime.Serial.Dispose();
            runtime.Gate.Dispose();
        }

        _runtimes.Clear();
        _rows.RaiseListChangedEvents = false;
        _rows.Clear();

        foreach (ScannerConfig scanner in _config.Scanners)
        {
            ScannerRow row = new()
            {
                Name = scanner.Name,
                StationGroup = scanner.StationGroup,
                PortName = scanner.PortName,
                PortStatus = scanner.Enabled ? "未打开" : "已停用",
                Mode = "—",
                PalletNo = "—",
                Progress = "—"
            };
            SerialScanner serial = new(scanner);
            serial.BarcodeRead += OnBarcodeRead;
            serial.Error += OnSerialError;
            ScannerRuntime runtime = new()
            {
                Config = scanner,
                Serial = serial,
                Row = row
            };
            _runtimes.Add(runtime);
            _rows.Add(row);
        }

        _rows.RaiseListChangedEvents = true;
        _rows.ResetBindings();

        foreach (ScannerRuntime runtime in _runtimes)
        {
            if (runtime.Config.Enabled)
            {
                TryOpen(runtime);
            }
        }

        if (_config.Scanners.Count == 0)
        {
            Log("系统", "尚未配置扫码枪，请点击“配置扫码枪”添加站群专用扫码枪", Color.DimGray);
        }
    }

    private void TryOpen(ScannerRuntime runtime)
    {
        try
        {
            runtime.Serial.Open();
            runtime.Row.PortStatus = "已连接";
            Log(runtime.Config.Name, "串口 " + runtime.Config.PortName + " 已打开", Color.DimGray);
        }
        catch (Exception ex)
        {
            runtime.Row.PortStatus = "打开失败";
            Log(runtime.Config.Name, "打开串口 " + runtime.Config.PortName + " 失败：" + ex.Message, Color.Firebrick);
        }
    }

    private void OpenAll()
    {
        foreach (ScannerRuntime runtime in _runtimes)
        {
            if (runtime.Config.Enabled && !runtime.Serial.IsOpen)
            {
                TryOpen(runtime);
            }
        }
    }

    private void CloseAll()
    {
        foreach (ScannerRuntime runtime in _runtimes)
        {
            runtime.Serial.Close();
            runtime.Row.PortStatus = runtime.Config.Enabled ? "已关闭" : "已停用";
        }
    }

    private void OnBarcodeRead(ScannerConfig config, string code)
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(() => _ = HandleBarcodeAsync(config, code)));
        }
        catch (InvalidOperationException)
        {
            // 窗口已关闭时忽略串口回调。
        }
    }

    private async Task HandleBarcodeAsync(ScannerConfig config, string code)
    {
        ScannerRuntime? runtime = _runtimes.FirstOrDefault(x => x.Config.Id == config.Id);
        if (runtime == null)
        {
            return;
        }

        DateTime now = DateTime.Now;
        if (runtime.LastCode == code && (now - runtime.LastCodeAt).TotalMilliseconds < DedupMilliseconds)
        {
            Log(runtime.Config.Name, "重复扫码已忽略：" + code, Color.Gray);
            return;
        }

        runtime.LastCode = code;
        runtime.LastCodeAt = now;

        if (!runtime.Gate.Wait(0))
        {
            Log(runtime.Config.Name, "上一笔扫码仍在处理，本次已忽略：" + code, Color.DarkOrange);
            return;
        }

        try
        {
            runtime.Row.LastCode = code;
            runtime.Row.LastResult = "处理中…";
            GunReportResponse result = await _client.ReportAsync(runtime.Config.StationGroup, code,
                CancellationToken.None);
            string action = string.IsNullOrWhiteSpace(result.Action) ? "扫码" : result.Action;
            string plc = result.PlcResult switch
            {
                1 => "PLC合格",
                2 => "PLC不合格",
                _ => "PLC未写"
            };

            if (result.Success)
            {
                runtime.Row.LastResult = action + "成功 · " + plc;
                Log(runtime.Config.Name, action + "成功：" + code + " → 托盘 " + (result.PalletNo ?? "—")
                    + "，" + plc + "，" + result.Message, Color.ForestGreen);
            }
            else
            {
                runtime.Row.LastResult = "失败（" + result.Code + "）" + result.Message;
                Log(runtime.Config.Name, action + "失败（" + result.Code + "）：" + code + "，"
                    + result.Message, Color.Firebrick);
            }

            await PollOneAsync(runtime);
        }
        catch (Exception ex)
        {
            runtime.Row.LastResult = "WCS 通讯失败";
            Log(runtime.Config.Name, "调用 WCS 失败：" + ex.Message, Color.Firebrick);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    private async Task PollAllAsync()
    {
        if (_polling)
        {
            return;
        }

        if ((DateTime.Now - _lastPollAt).TotalSeconds < _config.PollSeconds)
        {
            return;
        }

        _polling = true;
        _lastPollAt = DateTime.Now;
        try
        {
            foreach (ScannerRuntime runtime in _runtimes)
            {
                if (!runtime.Config.Enabled || !runtime.Serial.IsOpen)
                {
                    continue;
                }

                await PollOneAsync(runtime);
            }
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task PollOneAsync(ScannerRuntime runtime)
    {
        try
        {
            GunConfigResponse config = await _client.GetConfigAsync(runtime.Config.StationGroup,
                CancellationToken.None);
            runtime.LastConfig = config;
            if (!config.Success)
            {
                runtime.Row.Mode = "—";
                runtime.Row.PalletNo = "—";
                runtime.Row.Progress = "—";
                runtime.Row.PendingNg = 0;
                _statusLabel.Text = "WCS 返回：" + config.Message;
                return;
            }

            runtime.Row.Mode = config.Domestic ? "国内 · 扫追溯码" : "国外 · 扫箱码";
            runtime.Row.PalletNo = config.HasActivePallet ? config.PalletNo ?? "—" : "无待扫托盘";
            runtime.Row.Progress = config.HasActivePallet
                ? config.ScannedQuantity + "/" + config.PlanQuantity
                : "—";
            runtime.Row.PendingNg = config.PendingNgCount;
            _statusLabel.Text = "WCS 在线 · " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (Exception ex)
        {
            runtime.Row.Mode = "WCS 离线";
            runtime.Row.PalletNo = "—";
            runtime.Row.Progress = "—";
            runtime.Row.PendingNg = 0;
            _statusLabel.Text = "WCS 离线：" + ex.Message;
        }
    }

    private void SaveWcsUrl()
    {
        string url = _urlBox.Text.Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show(this, "请输入有效的 WCS 地址，例如 http://192.168.210.213:8080",
                "地址无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _config.WcsBaseUrl = url;
        ConfigStore.Save(_config);
        _client = new WcsGunClient(url);
        _urlBox.Text = url;
        _lastPollAt = DateTime.MinValue;
        Log("系统", "WCS 地址已保存：" + url, Color.DimGray);
    }

    private void OpenScannerConfig()
    {
        using ScannerConfigForm form = new(_config.Scanners.Select(x => x.Clone()).ToList());
        if (form.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        _config.Scanners = form.Scanners.ToList();
        ConfigStore.Save(_config);
        RebuildRuntimes();
        Log("系统", "扫码枪配置已保存，共 " + _config.Scanners.Count + " 台", Color.DimGray);
    }

    private void OnSerialError(ScannerConfig config, string message)
    {
        Log(config.Name, message, Color.Firebrick);
    }

    private void Log(string source, string message, Color color)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => Log(source, message, color)));
            return;
        }

        _log.SelectionStart = _log.TextLength;
        _log.SelectionLength = 0;
        _log.SelectionColor = color;
        _log.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] [" + source + "] " + message + "\r\n");
        _log.SelectionColor = _log.ForeColor;
        _log.ScrollToCaret();

        if (_log.Lines.Length > 2000)
        {
            string[] lines = _log.Lines;
            _log.Text = string.Join("\r\n", lines.Skip(lines.Length - 1500));
            _log.SelectionStart = _log.TextLength;
            _log.ScrollToCaret();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _pollTimer.Stop();
        foreach (ScannerRuntime runtime in _runtimes)
        {
            runtime.Serial.Dispose();
            runtime.Gate.Dispose();
        }

        _runtimes.Clear();
        base.OnFormClosing(e);
    }
}
