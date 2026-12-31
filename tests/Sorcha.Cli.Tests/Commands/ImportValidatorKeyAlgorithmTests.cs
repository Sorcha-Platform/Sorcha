// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cli.Commands;
using Sorcha.Cli.Infrastructure;
using Sorcha.Register.Models;

namespace Sorcha.Cli.Tests.Commands;

/// <summary>
/// SEC-016: <c>system-register import-validator-key</c> never assumes the key file's algorithm, and
/// CLI commands label a wallet signature with the algorithm the wallet reports.
/// </summary>
public class ImportValidatorKeyAlgorithmTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"import-key-alg-{Guid.NewGuid():N}");

    public ImportValidatorKeyAlgorithmTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    [Theory]
    [InlineData("""{"version":1,"mnemonic":"abandon"}""")]
    [InlineData("""{"version":1,"mnemonic":"abandon","algorithm":null}""")]
    [InlineData("""{"version":1,"mnemonic":"abandon","algorithm":"  "}""")]
    public void KeyFileAlgorithmError_NoAlgorithm_TellsTheOperatorToAddIt(string json)
    {
        var error = SystemRegisterImportValidatorKeyCommand.KeyFileAlgorithmError(json);

        error.Should().NotBeNull("recovering under a guessed algorithm derives a different, valid key");
        error.Should().Contain("\"algorithm\": \"ED25519\"", "a legacy file's fix must be spelled out");
    }

    [Theory]
    [InlineData("""{"algorithm":"BLS12-381"}""")]
    [InlineData("""{"algorithm":"ML-KEM-768"}""")] // a KEM cannot be a validator signing key
    public void KeyFileAlgorithmError_UnusableAlgorithm_IsRefused(string json)
    {
        SystemRegisterImportValidatorKeyCommand.KeyFileAlgorithmError(json)
            .Should().Contain("not a known signing algorithm");
    }

    [Theory]
    [InlineData("""{"algorithm":"ED25519"}""")]
    [InlineData("""{"Algorithm":"ml-dsa-65"}""")]
    public void KeyFileAlgorithmError_KnownSigningAlgorithm_IsAccepted(string json)
    {
        SystemRegisterImportValidatorKeyCommand.KeyFileAlgorithmError(json).Should().BeNull();
    }

    [Fact]
    public async Task CeremonyWrittenKeyFile_AlwaysPassesTheCheck()
    {
        var outputPath = Path.Combine(_tempDir, "genesis.json");
        await SystemRegisterCreateCommand.ExecuteCreateAsync("test-network", outputPath, "ED25519", CancellationToken.None);

        var json = await File.ReadAllTextAsync(Path.Combine(_tempDir, "genesis-validator-key.json"));

        SystemRegisterImportValidatorKeyCommand.KeyFileAlgorithmError(json)
            .Should().BeNull("the ceremony writer always records the algorithm");
    }

    [Theory]
    [InlineData("ED25519", SignatureAlgorithm.ED25519)]
    [InlineData("ML-DSA-65", SignatureAlgorithm.ML_DSA_65)]
    [InlineData("NISTP256", SignatureAlgorithm.NISTP256)]
    public void SignatureAlgorithmLabel_ReportedAlgorithm_IsUsed(string reported, SignatureAlgorithm expected)
    {
        SignatureAlgorithmLabel.TryResolve(reported, "x", out var algorithm, out var error).Should().BeTrue();
        algorithm.Should().Be(expected);
        error.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ED-25519")]
    public void SignatureAlgorithmLabel_AbsentOrUnknown_FailsWithAMessage(string? reported)
    {
        SignatureAlgorithmLabel.TryResolve(reported, "the individual's signature", out _, out var error)
            .Should().BeFalse("an absent algorithm used to be recorded as ED25519");
        error.Should().Contain("the individual's signature");
    }
}
