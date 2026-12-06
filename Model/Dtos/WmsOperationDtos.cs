using System.Text.Json.Serialization;

namespace Model.Dtos;

public sealed record WmsOutboundPalletQuery(string PalletNo, string? OrderNo = null, string? OutPort = null,
    string? LineNo = null, string? MaterialCode = null);

public sealed record WmsProgressQuery(string? OrderNo = null);

public sealed record WmsOutboundReportRequest(
    string RequestId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long TaskId,
    string PalletNo,
    string? RegulatoryCode = null,
    decimal? Quantity = null,
    string? Unit = null,
    string? Workstation = null);

public sealed record WmsPickReturnRequest(
    string RequestId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long TaskId,
    string OriginalPalletNo,
    string ReturnPalletNo,
    decimal RemainingQuantity,
    string Unit,
    string InboundPort);

public sealed record WmsEmptyPalletsRequest(string RequestId, string BottomPalletNo, int PalletCount, string InboundPort);

public sealed record WmsOperationReceipt(
    string? RequestId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    long? InboundTaskId,
    decimal? AppliedQuantity,
    decimal? ConfirmedQuantity,
    decimal? RemainingQuantity);

public sealed class WmsReportRejectedException(string message) : InvalidOperationException(message);

public sealed class WmsInboundConflictException(string message) : InvalidOperationException(message);
