using Microsoft.AspNetCore.Http;
using ModbusToolBox.Engine;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Api;

/// <summary>An exception code a device answered with [MB-AP] §7.</summary>
/// <param name="Code">The code, e.g. 2.</param>
/// <param name="Name">Its name, e.g. illegalDataAddress.</param>
public sealed record ApiModbusException(int Code, string Name);

/// <summary>A failed call, sent to the client as <c>application/problem+json</c> with this status.</summary>
public sealed class ApiException(int status, string title, string? detail = null) : Exception(title)
{
    public int Status { get; } = status;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;

    /// <summary>Extra members of the problem details (outcome, modbusException, connection, unit).</summary>
    public Dictionary<string, object?> Extensions { get; } = [];

    public static ApiException BadRequest(string title, string? detail = null) => new(StatusCodes.Status400BadRequest, title, detail);
    public static ApiException NotFound(string title, string? detail = null) => new(StatusCodes.Status404NotFound, title, detail);
    public static ApiException Forbidden(string title, string? detail = null) => new(StatusCodes.Status403Forbidden, title, detail);
    public static ApiException Conflict(string title, string? detail = null) => new(StatusCodes.Status409Conflict, title, detail);

    /// <summary>
    /// A transaction that didn't succeed: <c>502</c> when the device answered with an exception (with
    /// <c>modbusException</c>), sent a bad reply or the link failed; <c>504</c> when nothing answered in time.
    /// </summary>
    public static ApiException FromTransaction(ModbusTransaction t, string connection)
    {
        var e = t.Outcome switch
        {
            TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse ex => new ApiException(
                StatusCodes.Status502BadGateway,
                $"Unit {t.UnitId} answered with exception {(byte)ex.Code:X2} {ex.Code}.",
                ExplainException(ex.Code)),
            TransactionOutcome.Timeout => new ApiException(StatusCodes.Status504GatewayTimeout, $"No reply from unit {t.UnitId}.", t.Error),
            TransactionOutcome.InvalidResponse => new ApiException(StatusCodes.Status502BadGateway, $"Unit {t.UnitId} sent a reply that doesn't decode.", t.Error),
            _ => new ApiException(StatusCodes.Status502BadGateway, $"The link of '{connection}' failed.", t.Error),
        };
        e.Extensions["outcome"] = JsonName(t.Outcome.ToString());
        e.Extensions["connection"] = connection;
        e.Extensions["unit"] = (int)t.UnitId;
        if (t.Response is ExceptionResponse x) e.Extensions["modbusException"] = new ApiModbusException((byte)x.Code, JsonName(x.Code.ToString()));
        e.Extensions["attempts"] = t.Attempts;
        return e;
    }

    public IResult ToResult() => Results.Problem(statusCode: Status, title: Title, detail: Detail, extensions: Extensions);

    internal static string JsonName(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    internal static string ExplainException(ExceptionCode code) => code switch
    {
        ExceptionCode.IllegalFunction => "The device doesn't support this function.",
        ExceptionCode.IllegalDataAddress => "An address in the range doesn't exist on the device.",
        ExceptionCode.IllegalDataValue => "A value or quantity in the request isn't acceptable.",
        ExceptionCode.ServerDeviceFailure => "The device failed while performing the action.",
        ExceptionCode.Acknowledge => "Accepted; the device needs more time to finish.",
        ExceptionCode.ServerDeviceBusy => "The device is busy; retry later.",
        ExceptionCode.MemoryParityError => "The device found a memory parity error in a file record.",
        ExceptionCode.GatewayPathUnavailable => "The gateway has no path to this unit.",
        ExceptionCode.GatewayTargetDeviceFailedToRespond => "The gateway got no reply from the target device.",
        _ => "Non-standard exception code.",
    };
}
