// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using Microsoft.Extensions.Logging;

namespace Sorcha.UI.Core.Services.Feedback;

/// <summary>
/// Reports a caught exception to the user without showing them the exception.
/// </summary>
/// <remarks>
/// <c>ex.Message</c> is written for developers ("Response status code does not indicate success: 409
/// (Conflict)") and can carry internal detail. Logging and displaying in one call means the detail
/// cannot be dropped from the banner without being kept in the log. Exceptions whose message is
/// deliberately written for the user (<c>DeviceBindingException</c>, <c>InvitationApiException</c>)
/// are the exception: catch those by type and show their message.
/// </remarks>
public static class InlineFeedbackExtensions
{
    /// <summary>
    /// Logs <paramref name="exception"/> and shows a sticky error: what failed, then a plain reason.
    /// </summary>
    /// <param name="feedback">The feedback surface.</param>
    /// <param name="logger">Receives the full exception.</param>
    /// <param name="exception">The caught exception. Its message is never shown.</param>
    /// <param name="whatFailed">What the user was doing, e.g. "Failed to delete wallet". No full stop.</param>
    /// <returns>The assigned message id.</returns>
    public static Guid ShowFailure(
        this IInlineFeedback feedback, ILogger logger, Exception exception, string whatFailed)
    {
        ArgumentNullException.ThrowIfNull(feedback);
        ArgumentNullException.ThrowIfNull(logger);

        logger.LogError(exception, "{WhatFailed}", whatFailed);
        return feedback.ShowError($"{whatFailed}. {DescribeReason(exception)}", autoDismissMs: 0);
    }

    /// <summary>A plain-language reason and next step for <paramref name="exception"/>.</summary>
    public static string DescribeReason(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            HttpRequestException { StatusCode: { } status } => DescribeStatus(status),
            HttpRequestException => "The service could not be reached. Check your connection and try again.",
            OperationCanceledException or TimeoutException => "It took too long to respond. Try again in a moment.",
            _ => "Something went wrong. Try again in a moment.",
        };
    }

    private static string DescribeStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
            => "The details were not accepted. Check them and try again.",
        HttpStatusCode.Unauthorized => "Your session may have expired. Sign in again.",
        HttpStatusCode.Forbidden => "You do not have permission to do this.",
        HttpStatusCode.NotFound => "It could not be found.",
        HttpStatusCode.Conflict => "It conflicts with something that already exists or has changed. Refresh and try again.",
        HttpStatusCode.RequestEntityTooLarge => "It is too large.",
        HttpStatusCode.TooManyRequests => "There were too many requests. Wait a moment and try again.",
        >= HttpStatusCode.InternalServerError => "The service had a problem. Try again in a moment.",
        _ => "The request was not accepted.",
    };
}
