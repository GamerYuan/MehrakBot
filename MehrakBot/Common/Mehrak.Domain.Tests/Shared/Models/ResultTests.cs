using Mehrak.Domain.Shared.Models;

namespace Mehrak.Domain.Tests.Shared.Models;

[TestFixture]
public sealed class ResultTests
{
    private const string SensitivePayload = "C4N4RY-payload";
    private const string SensitiveUri = "https://example.invalid/result?token=C4N4RY-uri";

    [Test]
    public void Success_ExposesPayloadAndMetadata()
    {
        var result = Result<string>.Success(SensitivePayload, retCode: 7, requestUri: SensitiveUri);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Data, Is.EqualTo(SensitivePayload));
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.OK));
            Assert.That(result.ErrorMessage, Is.Null);
            Assert.That(result.RetCode, Is.EqualTo(7));
            Assert.That(result.RequestUri, Is.EqualTo(SensitiveUri));
            Assert.That(result.Error, Is.Null);
        });
    }

    [Test]
    public void Failure_ExposesReasonAndMetadata()
    {
        var result = Result<string>.Failure(StatusCode.Unauthorized, "Invalid credentials", SensitiveUri);

        var error = result.Error;

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Data, Is.Null);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Unauthorized));
            Assert.That(result.ErrorMessage, Is.EqualTo("Invalid credentials"));
            Assert.That(result.RetCode, Is.Null);
            Assert.That(result.RequestUri, Is.EqualTo(SensitiveUri));
            Assert.That(error, Is.Not.Null);
            Assert.That(error?.StatusCode, Is.EqualTo(StatusCode.Unauthorized));
            Assert.That(error?.ErrorMessage, Is.EqualTo("Invalid credentials"));
            Assert.That(error?.RequestUri, Is.EqualTo(SensitiveUri));
        });
    }

    [Test]
    public void Failure_WithoutMessageOrUri_KeepsThemNull()
    {
        var result = Result<int>.Failure(StatusCode.BotError);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Data, Is.Zero);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.BotError));
            Assert.That(result.ErrorMessage, Is.Null);
            Assert.That(result.RequestUri, Is.Null);
            Assert.That(result.Error, Is.Not.Null);
        });
    }

    [Test]
    public void DefaultResult_FailsClosedAsBotError()
    {
        var referenceResult = default(Result<string>);
        var valueResult = default(Result<int>);
        var explicitFailure = Result<string>.Failure(StatusCode.BotError, "explicit", SensitiveUri);

        Assert.Multiple(() =>
        {
            // The default value has no case: its union value is null, so neither case type matches it.
            Assert.That(referenceResult.Value, Is.Null);
            Assert.That(referenceResult is ResultSuccess<string>, Is.False);
            Assert.That(referenceResult is ResultFailure, Is.False);

            // The projections fail closed instead of reporting a stored failure.
            Assert.That(referenceResult.IsSuccess, Is.False);
            Assert.That(referenceResult.Data, Is.Null);
            Assert.That(referenceResult.StatusCode, Is.EqualTo(StatusCode.BotError));
            Assert.That(referenceResult.Error, Is.Not.Null);
            Assert.That(referenceResult.Error?.StatusCode, Is.EqualTo(StatusCode.BotError));
            Assert.That(referenceResult.ErrorMessage, Is.Null);
            Assert.That(referenceResult.RetCode, Is.Null);
            Assert.That(referenceResult.RequestUri, Is.Null);

            // An explicit failure is a case and keeps its own message and URI.
            Assert.That(explicitFailure is ResultFailure, Is.True);
            Assert.That(explicitFailure.Error?.StatusCode, Is.EqualTo(StatusCode.BotError));
            Assert.That(explicitFailure.Error?.ErrorMessage, Is.EqualTo("explicit"));
            Assert.That(explicitFailure.Error?.RequestUri, Is.EqualTo(SensitiveUri));

            Assert.That(valueResult is ResultFailure, Is.False);
            Assert.That(valueResult.IsSuccess, Is.False);
            Assert.That(valueResult.Data, Is.Zero);
            Assert.That(valueResult.StatusCode, Is.EqualTo(StatusCode.BotError));
            Assert.That(valueResult.Error?.StatusCode, Is.EqualTo(StatusCode.BotError));
        });
    }

    [Test]
    public void CaseValues_ConvertToResults()
    {
        Result<string> success = new ResultSuccess<string>(SensitivePayload, 5, SensitiveUri);
        Result<string> failure = new ResultFailure(StatusCode.BadParameter, "Invalid code", SensitiveUri);

        Assert.Multiple(() =>
        {
            Assert.That(success.IsSuccess, Is.True);
            Assert.That(success.Data, Is.EqualTo(SensitivePayload));
            Assert.That(success.RetCode, Is.EqualTo(5));
            Assert.That(success.RequestUri, Is.EqualTo(SensitiveUri));
            Assert.That(failure.IsSuccess, Is.False);
            Assert.That(failure.StatusCode, Is.EqualTo(StatusCode.BadParameter));
            Assert.That(failure.ErrorMessage, Is.EqualTo("Invalid code"));
        });
    }

    [Test]
    public void Failure_IsForwardedAcrossPayloadTypesThroughError()
    {
        var source = Result<int>.Failure(StatusCode.Timeout, "Request timed out", SensitiveUri);

        var forwarded = ForwardFailure<string, int>(source);

        Assert.Multiple(() =>
        {
            Assert.That(forwarded.IsSuccess, Is.False);
            Assert.That(forwarded.StatusCode, Is.EqualTo(StatusCode.Timeout));
            Assert.That(forwarded.ErrorMessage, Is.EqualTo("Request timed out"));
            Assert.That(forwarded.RequestUri, Is.EqualTo(SensitiveUri));
            Assert.That(forwarded.Error, Is.SameAs(source.Error));
        });
    }

    [Test]
    public void IsSuccessNarrowsDataAndError()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Describe(Result<int>.Success(42)), Is.EqualTo("data:42"));
            Assert.That(Describe(Result<int>.Failure(StatusCode.ExternalServerError, "upstream failed")),
                Is.EqualTo("failure:upstream failed"));
            Assert.That(Describe(Result<int>.Failure(StatusCode.BotError)), Is.EqualTo("failure:"));
        });
    }

    [Test]
    public void FromCancellation_ReportsCancelledForCancelledToken()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        var result = Result<string>.FromCancellation(source.Token, SensitiveUri);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Cancelled));
            Assert.That(result.ErrorMessage, Is.EqualTo("Request was cancelled"));
            Assert.That(result.RequestUri, Is.EqualTo(SensitiveUri));
        });
    }

    [Test]
    public void FromCancellation_ReportsTimeoutForLiveToken()
    {
        var result = Result<string>.FromCancellation(CancellationToken.None, SensitiveUri);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Timeout));
            Assert.That(result.ErrorMessage, Is.EqualTo("Request timed out"));
            Assert.That(result.RequestUri, Is.EqualTo(SensitiveUri));
        });
    }

    [Test]
    public void Success_RejectsNullPayload()
    {
        Assert.Throws<ArgumentNullException>(() => Result<string>.Success(null!));
    }

    [Test]
    public void Success_RejectsNonOkStatus()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            Result<string>.Success(SensitivePayload, statusCode: StatusCode.BotError));

        Assert.That(exception.ParamName, Is.EqualTo("statusCode"));
    }

    [Test]
    public void Failure_RejectsOkStatus()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => Result<string>.Failure(StatusCode.OK));

        Assert.That(exception.ParamName, Is.EqualTo("statusCode"));
    }

    [Test]
    public void ToString_DoesNotExposePayloadMessageOrUri()
    {
        var success = Result<string>.Success(SensitivePayload, requestUri: SensitiveUri);
        var failure = Result<string>.Failure(StatusCode.ExternalServerError, SensitivePayload, SensitiveUri);
        var successCase = new ResultSuccess<string>(SensitivePayload, requestUri: SensitiveUri);
        var failureCase = new ResultFailure(StatusCode.ExternalServerError, SensitivePayload, SensitiveUri);

        Assert.Multiple(() =>
        {
            Assert.That(success.ToString(), Is.EqualTo(nameof(StatusCode.OK)));
            Assert.That(failure.ToString(), Is.EqualTo(nameof(StatusCode.ExternalServerError)));
            Assert.That(default(Result<string>).ToString(), Is.EqualTo(nameof(StatusCode.BotError)));
            Assert.That(success.ToString(), Does.Not.Contain("C4N4RY"));
            Assert.That(failure.ToString(), Does.Not.Contain("C4N4RY"));
            Assert.That(default(Result<string>).ToString(), Does.Not.Contain("C4N4RY"));
            Assert.That(successCase.ToString(), Does.Not.Contain("C4N4RY"));
            Assert.That(failureCase.ToString(), Does.Not.Contain("C4N4RY"));
        });
    }

    private static string Describe(Result<int> result)
    {
        if (result.IsSuccess)
            return $"data:{result.Data}";

        return $"failure:{result.Error.ErrorMessage}";
    }

    private static Result<TOut> ForwardFailure<TOut, TIn>(Result<TIn> result)
    {
        if (!result.IsSuccess)
            return result.Error;

        throw new InvalidOperationException("The supplied result is not a failure.");
    }
}
