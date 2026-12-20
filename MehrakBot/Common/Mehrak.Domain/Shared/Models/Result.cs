#region

using System.Diagnostics.CodeAnalysis;

#endregion

namespace Mehrak.Domain.Shared.Models;

/// <summary>
/// Payload and metadata of a successful <see cref="Result{T}"/>. A success always carries non-null data.
/// </summary>
public sealed class ResultSuccess<T>
{
    public ResultSuccess(T data, int retCode = 0, string? requestUri = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        Data = data;
        RetCode = retCode;
        RequestUri = requestUri;
    }

    public T Data { get; }

    public int RetCode { get; }

    public string? RequestUri { get; }
}

/// <summary>
/// Reason of a failed <see cref="Result{T}"/>. The status is never <see cref="StatusCode.OK"/>; the message and the
/// URI are optional because a failure can be known before either exists.
/// </summary>
public sealed class ResultFailure
{
    public ResultFailure(StatusCode statusCode, string? errorMessage = null, string? requestUri = null)
    {
        if (statusCode == StatusCode.OK)
            throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode,
                "A failure cannot carry StatusCode.OK; use a successful result instead.");

        StatusCode = statusCode;
        ErrorMessage = errorMessage;
        RequestUri = requestUri;
    }

    public StatusCode StatusCode { get; }

    public string? ErrorMessage { get; }

    public string? RequestUri { get; }
}

/// <summary>
/// Outcome of one request: exactly one <see cref="ResultSuccess{T}"/> payload or one <see cref="ResultFailure"/>.
/// The default value carries neither case (its union value is null), so it is not a <see cref="ResultFailure"/>.
/// The projections fail closed instead: <see cref="IsSuccess"/> is false, <see cref="StatusCode"/> reports
/// <see cref="StatusCode.BotError"/> and <see cref="Error"/> synthesizes a <see cref="StatusCode.BotError"/>
/// failure, while <see cref="Data"/>, <see cref="RetCode"/>, <see cref="ErrorMessage"/> and
/// <see cref="RequestUri"/> stay default or null.
/// </summary>
public union Result<T>(ResultSuccess<T>, ResultFailure)
{
    private static readonly ResultFailure DefaultFailure = new(StatusCode.BotError);

    [MemberNotNullWhen(true, nameof(Data))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess => this is ResultSuccess<T>;

    public T? Data => this is ResultSuccess<T> success ? success.Data : default;

    public StatusCode StatusCode => this switch
    {
        ResultFailure failure => failure.StatusCode,
        ResultSuccess<T> => StatusCode.OK,
        null => StatusCode.BotError
    };

    public string? ErrorMessage => this is ResultFailure failure ? failure.ErrorMessage : null;

    public int? RetCode => this is ResultSuccess<T> success ? success.RetCode : null;

    public string? RequestUri => this switch
    {
        ResultSuccess<T> success => success.RequestUri,
        ResultFailure failure => failure.RequestUri,
        null => null
    };

    public ResultFailure? Error => this switch
    {
        ResultSuccess<T> => null,
        ResultFailure failure => failure,
        null => DefaultFailure
    };

    /// <summary>
    /// Renders only the status, so a result logged as a scalar never exposes its payload, message or URI.
    /// </summary>
    public override string ToString()
    {
        return StatusCode.ToString();
    }

    public static Result<T> Success(T data, int retCode = 0, StatusCode statusCode = StatusCode.OK,
        string? requestUri = null)
    {
        if (statusCode != StatusCode.OK)
            throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode,
                "A success must carry StatusCode.OK; use Failure for a non-OK outcome.");

        return new ResultSuccess<T>(data, retCode, requestUri);
    }

    public static Result<T> Failure(StatusCode statusCode, string? errorMessage = null, string? requestUri = null)
    {
        return new ResultFailure(statusCode, errorMessage, requestUri);
    }

    public static Result<T> FromCancellation(CancellationToken cancellationToken, string? requestUri = null)
    {
        return cancellationToken.IsCancellationRequested
            ? Failure(StatusCode.Cancelled, "Request was cancelled", requestUri)
            : Failure(StatusCode.Timeout, "Request timed out", requestUri);
    }
}

public enum StatusCode
{
    OK = 0,
    BadParameter = 400,
    Unauthorized = 401,
    Cancelled = 499,
    BotError = 500,
    Timeout = 504,
    ExternalServerError = 600
}
