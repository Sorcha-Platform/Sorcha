// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Contracts.Models;
using Sorcha.Wallet.Core.Domain;
using Sorcha.Wallet.Core.Domain.Enums;
using Sorcha.Wallet.Core.Exceptions;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Service.Endpoints;
using Xunit;
using WalletEntity = Sorcha.Wallet.Core.Domain.Entities.Wallet;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// SEC-016 D5 = A at the REST boundary: what <c>POST /api/v1/wallets/{address}/sign</c> returns when a
/// wallet holds no stored key for the requested context, and that a KMS-resident wallet refuses a
/// purpose context instead of signing it with its primary key.
/// </summary>
public class PurposeKeySigningEndpointTests
{
    private readonly InMemoryWalletRepository _repository = new();

    private static HttpContext UserContext(string platformUserId) => new DefaultHttpContext
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("platform_user_id", platformUserId)], "Test"))
    };

    private async Task<IResult> SignAsync(WalletManager manager, string address, string derivationPath)
    {
        var method = typeof(WalletEndpoints).GetMethod("SignTransaction", BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        var request = new SignTransactionRequest
        {
            TransactionData = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData("tx"u8.ToArray())),
            IsPreHashed = true,
            DerivationPath = derivationPath,
        };
        return await (Task<IResult>)method!.Invoke(null, [
            address, request, manager, null,
            new DelegationService(_repository, NullLogger<DelegationService>.Instance),
            UserContext("alice"), NullLogger<Program>.Instance, CancellationToken.None,
        ])!;
    }

    [Fact]
    public async Task SigningAtAPathTheWalletHoldsNoKeyFor_Returns409NamingIt()
    {
        var manager = PurposeKeyCustodyTests.RealWalletServiceStack(_repository).Manager;
        var (wallet, _) = await manager.CreateWalletAsync("w", "ED25519", "alice", "tenant-1", wordCount: 12);

        var result = await SignAsync(manager, wallet.Address, "m/44'/0'/0'/0/5");

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = ((IValueHttpResult)result).Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Title.Should().Be("Derived Key Not Available");
        problem.Detail.Should().Contain("m/44'/0'/0'/0/5").And.NotContain("PRIVATE", "the problem carries no key material");
    }

    private static WalletEntity KmsWallet(string address) => new()
    {
        Address = address,
        EncryptedPrivateKey = string.Empty,
        EncryptionKeyId = string.Empty,
        Algorithm = "NISTP256",
        Owner = "alice",
        Tenant = "tenant-1",
        Name = "kms",
        PublicKey = Convert.ToBase64String(new byte[64]),
        SigningMode = SigningMode.KmsResident,
        KmsKeyId = "kms-key-1",
        Status = WalletStatus.Active,
    };

    [Fact]
    public async Task AKmsResidentWallet_RefusesAPurposeContext_RatherThanSigningWithItsPrimaryKey()
    {
        // Before: the KMS branch ignored derivationPath, so a docket-signing request silently got a
        // signature from the primary key. Now it is the same typed refusal as a missing stored key.
        var manager = PurposeKeyCustodyTests.RealWalletServiceStack(_repository).Manager;
        await _repository.AddAsync(KmsWallet("ws1qkms"));

        var act = () => manager.SignTransactionWithAlgorithmAsync(
            "ws1qkms", new byte[32], SorchaDerivationPaths.DocketSigning, isPreHashed: true);

        (await act.Should().ThrowAsync<DerivedKeyNotFoundException>())
            .Which.DerivationContext.Should().Be(SorchaDerivationPaths.DocketSigning);

        var rest = await SignAsync(manager, "ws1qkms", SorchaDerivationPaths.DocketSigning);
        ((IStatusCodeHttpResult)rest).StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task AKmsResidentWallet_NamingThePrimaryPath_StillReachesTheKms()
    {
        // The counterpart: the refusal must not also block the primary key. With no KMS provider
        // registered the call fails AT the KMS, which proves the path got past the refusal.
        var manager = PurposeKeyCustodyTests.RealWalletServiceStack(_repository).Manager;
        await _repository.AddAsync(KmsWallet("ws1qkms2"));

        var act = () => manager.SignTransactionWithAlgorithmAsync(
            "ws1qkms2", new byte[32], "m/44'/0'/0'/0/0", isPreHashed: true);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*KMS signing is not available*");
    }
}
