using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ScanGun;

/// <summary>WCS /api/scan/gun/config 响应。</summary>
internal sealed class GunConfigResponse
{
    public bool Success { get; set; }

    public int Code { get; set; }

    public string Message { get; set; } = "";

    public int StationGroup { get; set; }

    public bool HasActivePallet { get; set; }

    public string? PalletNo { get; set; }

    public long TaskId { get; set; }

    public long WmsTaskId { get; set; }

    public bool Domestic { get; set; }

    public string Mode { get; set; } = "";

    public string CodeType { get; set; } = "";

    public int PlanQuantity { get; set; }

    public int ScannedQuantity { get; set; }

    public int PendingNgCount { get; set; }
}

/// <summary>WCS /api/scan/gun/report 响应。</summary>
internal sealed class GunReportResponse
{
    public bool Success { get; set; }

    public int Code { get; set; }

    public string Message { get; set; } = "";

    public long RecordId { get; set; }

    public string Action { get; set; } = "";

    public string? PalletNo { get; set; }

    public int PlcResult { get; set; }

    public string Mode { get; set; } = "";

    public int PlanQuantity { get; set; }

    public int ScannedQuantity { get; set; }
}

/// <summary>界面表格行：一台扫码枪的实时状态。</summary>
internal sealed class ScannerRow : INotifyPropertyChanged
{
    private string _name = "";
    private int _stationGroup;
    private string _portName = "";
    private string _portStatus = "未打开";
    private string _mode = "—";
    private string _palletNo = "—";
    private string _progress = "—";
    private int _pendingNg;
    private string _lastCode = "";
    private string _lastResult = "";

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }

    public int StationGroup
    {
        get => _stationGroup;
        set => Set(ref _stationGroup, value);
    }

    public string PortName
    {
        get => _portName;
        set => Set(ref _portName, value);
    }

    public string PortStatus
    {
        get => _portStatus;
        set => Set(ref _portStatus, value);
    }

    public string Mode
    {
        get => _mode;
        set => Set(ref _mode, value);
    }

    public string PalletNo
    {
        get => _palletNo;
        set => Set(ref _palletNo, value);
    }

    public string Progress
    {
        get => _progress;
        set => Set(ref _progress, value);
    }

    public int PendingNg
    {
        get => _pendingNg;
        set => Set(ref _pendingNg, value);
    }

    public string LastCode
    {
        get => _lastCode;
        set => Set(ref _lastCode, value);
    }

    public string LastResult
    {
        get => _lastResult;
        set => Set(ref _lastResult, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>一台扫码枪的运行实例：配置、串口、互斥锁和最近一次 WCS 状态。</summary>
internal sealed class ScannerRuntime
{
    public required ScannerConfig Config { get; init; }

    public required SerialScanner Serial { get; init; }

    public required ScannerRow Row { get; init; }

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public GunConfigResponse? LastConfig { get; set; }

    public DateTime LastPollAt { get; set; } = DateTime.MinValue;

    public string? LastCode { get; set; }

    public DateTime LastCodeAt { get; set; } = DateTime.MinValue;
}
