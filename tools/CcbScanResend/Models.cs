namespace CcbScanResend;

internal sealed class PagedResult<T>
{
    public int Total { get; set; }
    public List<T> Items { get; set; } = new();
}

internal sealed class LedgerRow
{
    public long Id { get; set; }
    public string? Palletno { get; set; }
    public long Taskid { get; set; }
    public int Stationno { get; set; }
}

internal sealed class TaskInfo
{
    public long Id { get; set; }
    public long Wmsoutboundtaskid { get; set; }
}

internal sealed class ScanRow
{
    public long Id { get; set; }
    public string? Palletno { get; set; }
    public string? Recognitionstatus { get; set; }
    public string? Processstatus { get; set; }
    public string? Processmessage { get; set; }
    public string? Tracecode { get; set; }
}

internal sealed class ResendResult
{
    public bool Success { get; set; }
    public int Code { get; set; }
    public string? Message { get; set; }
}

internal sealed record TargetInfo(string PalletNo, long TaskId, int StationNo, long WmsTaskId);
