// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.UI.Core.Services.Feedback;
using Xunit;

namespace Sorcha.UI.Core.Tests.Services.Feedback;

/// <summary>Unit tests for <see cref="InlineFeedbackExtensions"/>.</summary>
public sealed class InlineFeedbackExtensionsTests
{
    private const string Secret = "Host=tenant-db;Password=hunter2";

    [Fact]
    public void ShowFailure_ShowsStickyErrorWithoutTheExceptionMessage()
    {
        using var feedback = new InlineFeedback();

        feedback.ShowFailure(Mock.Of<ILogger>(), new InvalidOperationException(Secret), "Failed to delete wallet");

        var entry = feedback.CurrentMessages.Should().ContainSingle().Subject;
        entry.Severity.Should().Be(InlineFeedbackSeverity.Error);
        entry.AutoDismissMs.Should().Be(0);
        entry.Message.Should().StartWith("Failed to delete wallet. ").And.NotContain("hunter2");
    }

    [Fact]
    public void ShowFailure_LogsTheFullException()
    {
        using var feedback = new InlineFeedback();
        var logger = new Mock<ILogger>();
        var exception = new InvalidOperationException(Secret);

        feedback.ShowFailure(logger.Object, exception, "Failed to delete wallet");

        logger.Verify(l => l.Log(
            LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), exception,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "not accepted")]
    [InlineData(HttpStatusCode.Unauthorized, "Sign in again")]
    [InlineData(HttpStatusCode.Forbidden, "permission")]
    [InlineData(HttpStatusCode.NotFound, "could not be found")]
    [InlineData(HttpStatusCode.Conflict, "conflicts")]
    [InlineData(HttpStatusCode.TooManyRequests, "too many requests")]
    [InlineData(HttpStatusCode.InternalServerError, "service had a problem")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "service had a problem")]
    [InlineData(HttpStatusCode.Gone, "not accepted")]
    public void DescribeReason_HttpStatus_GivesMatchingReason(HttpStatusCode status, string expected)
        => InlineFeedbackExtensions.DescribeReason(new HttpRequestException(Secret, null, status))
            .Should().Contain(expected).And.NotContain("hunter2");

    [Fact]
    public void DescribeReason_NoHttpStatus_SaysUnreachable()
        => InlineFeedbackExtensions.DescribeReason(new HttpRequestException(Secret))
            .Should().Contain("could not be reached");

    [Fact]
    public void DescribeReason_HttpClientTimeout_SaysTooLong()
        => InlineFeedbackExtensions.DescribeReason(new TaskCanceledException(Secret))
            .Should().Contain("too long");
}
