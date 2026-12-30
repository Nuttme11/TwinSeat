namespace TwinSeat.Core.Common;

/// <summary>
/// Lightweight result type for operations that can fail without throwing exceptions.
/// </summary>
/// <typeparam name="T">Payload type on success.</typeparam>
public sealed record Result<T>
{
    public bool IsSuccess { get; }
    public T? Value { get; }
    public string? ErrorMessage { get; }
    public string? ErrorCode { get; }

    private Result(bool isSuccess, T? value, string? errorMessage, string? errorCode)
    {
        IsSuccess = isSuccess;
        Value = value;
        ErrorMessage = errorMessage;
        ErrorCode = errorCode;
    }

    public static Result<T> Success(T value) => new(true, value, null, null);

    public static Result<T> Failure(string errorMessage, string? errorCode = null) =>
        new(false, default, errorMessage, errorCode);
}

/// <summary>
/// Non-generic result helper for void-returning operations.
/// </summary>
public sealed record Result
{
    public bool IsSuccess { get; }
    public string? ErrorMessage { get; }
    public string? ErrorCode { get; }

    private Result(bool isSuccess, string? errorMessage, string? errorCode)
    {
        IsSuccess = isSuccess;
        ErrorMessage = errorMessage;
        ErrorCode = errorCode;
    }

    public static Result Success() => new(true, null, null);

    public static Result Failure(string errorMessage, string? errorCode = null) =>
        new(false, errorMessage, errorCode);
}
