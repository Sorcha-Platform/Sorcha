// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using Sorcha.UI.Core.Components.Feedback;
using Sorcha.UI.Core.Services.Feedback;
using Xunit;

namespace Sorcha.UI.Core.Tests.Components.Feedback;

/// <summary>
/// bunit smoke for <see cref="InlineFeedbackHost"/> — proves the component
/// resolves its DI dependency and renders a clean container when there are
/// no messages. The full message-rendering integration is exercised by the
/// Playwright E2E suite; rendering <c>MudAlert</c> inside <c>@foreach</c>
/// under bunit hits a known render-tree diff edge case and isn't worth
/// fighting at unit-test scope when the service-side contract is already
/// covered by <see cref="InlineFeedbackTests"/>.
/// </summary>
public sealed class InlineFeedbackHostTests : BunitContext
{
    private readonly InlineFeedback _feedback = new();

    public InlineFeedbackHostTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton<IInlineFeedback>(_feedback);
        // Issue #1266: the host translates an inbox entry's API detailHref into an in-app route
        // before navigating. This class builds on BunitContext directly rather than
        // ComponentTestFixture, so it registers the router itself.
        Services.AddScoped<
            Sorcha.UI.Components.User.Services.Shared.IInboxDetailRouter,
            Sorcha.UI.Components.User.Services.Shared.DefaultInboxDetailRouter>();
    }

    [Fact]
    public void Host_WithNoMessages_RendersEmptyContainer()
    {
        var cut = Render<InlineFeedbackHost>();

        cut.Find("[data-testid='inline-feedback-host']").TextContent.Trim()
            .Should().BeEmpty();
    }

    [Fact]
    public void Host_Container_IsAPoliteLiveRegion()
    {
        // The host is the platform-wide feedback surface; without a live region
        // screen-reader users never hear success/error messages.
        var cut = Render<InlineFeedbackHost>();

        var host = cut.Find("[data-testid='inline-feedback-host']");
        host.GetAttribute("aria-live").Should().Be("polite");
        host.GetAttribute("aria-atomic").Should().Be("false");
    }

    [Fact]
    public void Navigation_ToAnotherPage_DismissesStickyErrorsFromThePageLeft()
    {
        Navigation.NavigateTo("wallets");
        Render<InlineFeedbackHost>();
        _feedback.ShowError("Failed to load wallet", autoDismissMs: 0);

        Navigation.NavigateTo("my-actions");

        _feedback.CurrentMessages.Should().BeEmpty();
    }

    /// <summary>
    /// Issue #1277: a submission raises must-acknowledge warnings and THEN navigates to my-actions.
    /// Clearing everything on navigation would silently discard them again.
    /// </summary>
    [Fact]
    public void Navigation_ToAnotherPage_KeepsStickyWarningsAndTimedMessages()
    {
        Navigation.NavigateTo("new-submissions");
        Render<InlineFeedbackHost>();
        _feedback.ShowWarning("Your portrait was too large", autoDismissMs: 0);
        _feedback.ShowSuccess("Submission completed", autoDismissMs: 60_000);

        Navigation.NavigateTo("my-actions");

        _feedback.CurrentMessages.Select(m => m.Message).Should()
            .BeEquivalentTo("Your portrait was too large", "Submission completed");
    }

    [Fact]
    public void Navigation_QueryOnly_KeepsStickyErrors()
    {
        Navigation.NavigateTo("designer/blueprint?stage=describe");
        Render<InlineFeedbackHost>();
        _feedback.ShowError("Publishing failed", autoDismissMs: 0);

        Navigation.NavigateTo("designer/blueprint?stage=understand");

        _feedback.CurrentMessages.Should().ContainSingle();
    }

    /// <summary>
    /// The router subscribes to LocationChanged before the host, so a page that fails during its own
    /// initialisation raises its error BEFORE the host hears about the navigation.
    /// </summary>
    [Fact]
    public void Navigation_KeepsErrorRaisedByTheIncomingPage()
    {
        Navigation.NavigateTo("wallets");
        Navigation.LocationChanged += (_, _) => _feedback.ShowError("New page failed", autoDismissMs: 0);
        Render<InlineFeedbackHost>();

        Navigation.NavigateTo("my-actions");

        _feedback.CurrentMessages.Should().ContainSingle().Which.Message.Should().Be("New page failed");
    }

    private NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();
}
