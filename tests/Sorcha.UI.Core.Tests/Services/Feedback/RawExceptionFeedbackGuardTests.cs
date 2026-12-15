// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Sorcha.UI.Core.Tests.Services.Feedback;

/// <summary>
/// Fails when UI code passes <c>ex.Message</c> straight to <c>IInlineFeedback</c>. Use
/// <c>Feedback.ShowFailure(Logger, ex, "Failed to ...")</c>, which logs the detail instead.
/// </summary>
public sealed partial class RawExceptionFeedbackGuardTests
{
    // Catches of exception types whose message is written for the user. Counts, so adding another
    // raw call to one of these files still fails.
    private static readonly Dictionary<string, int> UserFacingExceptionTypes = new()
    {
        ["InvitationsPanel.razor"] = 1, // InvitationApiException
        ["CredentialDetail.razor"] = 2, // DeviceBindingException
    };

    [Fact]
    public void UiSource_NeverShowsRawExceptionMessages()
    {
        var files = UiSourceFiles().ToList();
        files.Should().HaveCountGreaterThan(100, "an empty scan would pass vacuously");

        var found = files
            .Select(f => (Name: Path.GetFileName(f), Count: RawCall().Count(File.ReadAllText(f))))
            .Where(x => x.Count > 0)
            .ToDictionary(x => x.Name, x => x.Count);

        found.Should().BeEquivalentTo(UserFacingExceptionTypes);
    }

    [Theory]
    [InlineData("Feedback.ShowError($\"Failed: {ex.Message}\", autoDismissMs: 0);", 1)]
    [InlineData("Feedback.ShowWarning(\n    ex.Message);", 1)]
    [InlineData("_feedback.ShowError(jsonEx.Message);", 1)]
    [InlineData("Feedback.ShowError(outcome.Message);", 0)]
    [InlineData("Feedback.ShowFailure(Logger, ex, \"Failed\"); var m = ex.Message;", 0)]
    public void RawCall_MatchesOnlyExceptionMessagesPassedToFeedback(string source, int expected)
        => RawCall().Count(source).Should().Be(expected);

    private static IEnumerable<string> UiSourceFiles()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Sorcha.sln")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull("the test must run from inside the repository");
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Apps"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}"));
    }

    [GeneratedRegex(@"[Ff]eedback\.Show(?:Success|Error|Info|Warning)\([^;]*?\b(?:ex|e|exception|\w+Ex)\.Message\b")]
    private static partial Regex RawCall();
}
