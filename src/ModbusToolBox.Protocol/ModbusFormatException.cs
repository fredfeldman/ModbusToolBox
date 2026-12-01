namespace ModbusToolBox.Protocol;

/// <summary>
/// Thrown when a PDU cannot be decoded. <see cref="SuggestedException"/> is the exception
/// code a server should answer with, following the request-processing state diagrams in [MB-AP] §6.
/// </summary>
public sealed class ModbusFormatException(string message, ExceptionCode suggestedException = ExceptionCode.IllegalDataValue)
    : Exception(message)
{
    public ExceptionCode SuggestedException { get; } = suggestedException;
}

/// <summary>A request that is well-formed but breaks a rule a server must enforce.</summary>
public sealed record ValidationError(ExceptionCode Code, string Message);
