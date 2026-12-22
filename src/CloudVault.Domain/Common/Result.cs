namespace CloudVault.Domain.Common;

public enum ErrorKind
{
    None = 0,
    Validation,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    QuotaExceeded,
    Network,
    Storage,
    Integrity,
    NotConfigured,
    Cancelled,
    Server
}

public sealed record AppError(ErrorKind Kind, string Message, string? Code = null);

public class Result
{
    public bool IsSuccess { get; }
    public AppError? Error { get; }

    protected Result(bool isSuccess, AppError? error)
    {
        IsSuccess = isSuccess;
        Error = error;
    }

    public static Result Success() => new(true, null);
    public static Result Failure(ErrorKind kind, string message, string? code = null) => new(false, new AppError(kind, message, code));
}

public sealed class Result<T> : Result
{
    public T? Value { get; }

    private Result(bool isSuccess, T? value, AppError? error) : base(isSuccess, error)
    {
        Value = value;
    }

    public static Result<T> Success(T value) => new(true, value, null);
    public new static Result<T> Failure(ErrorKind kind, string message, string? code = null) => new(false, default, new AppError(kind, message, code));
}
