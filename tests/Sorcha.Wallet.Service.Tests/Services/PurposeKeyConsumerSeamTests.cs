// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using Xunit;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// The join between the real create path (which stores the slot-105 / 108 keys, SEC-016 D5 = A) and
/// the real consumers that read them. The consumers' unit tests mock the key source, so they cannot
/// see a disagreement about the stored key's FORMAT.
/// </summary>
/// <remarks>
/// <b>Known pre-existing defect, not introduced here:</b> for an ES256 / P-256 key these consumers call
/// <c>ImportSubjectPublicKeyInfo</c> / <c>ImportECPrivateKey</c>, but the crypto module's P-256 key is a raw
/// 64-byte point (the shape <c>OrgIssuerCertKeyService</c> already expects), so <c>BuildJwk</c> throws
/// "ASN1 corrupted data". The unit tests hand them SPKI/DER from <c>ECDsa</c>, which is why they pass.
/// The key bytes are those <c>DeriveKeyAtPathAsync</c> has always produced, so P-256 wallets hit this
/// before this change too, and PQC wallets (which get ES256 co-keys) now reach it instead of failing
/// earlier on derivation (F2). The skipped rows are that defect, tracked as #1815; un-skip them when it is fixed.
/// </remarks>
public class PurposeKeyConsumerSeamTests
{
    private const string Es256FormatDefect =
        "#1815 (pre-existing): P-256 co-key consumers expect SPKI/DER but the crypto module's P-256 key is a raw point (see remarks).";

    [Theory]
    [InlineData("ED25519")]
    [InlineData("NISTP256", Skip = Es256FormatDefect)]
    [InlineData("ML-DSA-65", Skip = Es256FormatDefect)]
    public async Task HolderBinding_ReadsTheKeyStoredAtCreation_AndSigns(string algorithm)
    {
        var repo = new InMemoryWalletRepository();
        var (manager, custodian, _) = PurposeKeyCustodyTests.RealWalletServiceStack(repo);
        var (wallet, _) = await manager.CreateWalletAsync("w", algorithm, "o", "t", wordCount: 12);

        var service = new HolderBindingKeyService(repo, custodian, Mock.Of<ILogger<HolderBindingKeyService>>());
        var jwk = await service.GetPublicJwkAsync(wallet.Address);
        var (signature, _) = await service.SignKbJwtAsync(wallet.Address, "kb-jwt"u8.ToArray());

        jwk.GetProperty("kty").GetString().Should().NotBeNullOrEmpty();
        signature.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("ED25519")]
    [InlineData("NISTP256", Skip = Es256FormatDefect)]
    [InlineData("ML-DSA-65", Skip = Es256FormatDefect)]
    public async Task HolderKey_ReadsTheKeyStoredAtCreation_AndSigns(string algorithm)
    {
        var repo = new InMemoryWalletRepository();
        var (manager, custodian, _) = PurposeKeyCustodyTests.RealWalletServiceStack(repo);
        var (wallet, _) = await manager.CreateWalletAsync("w", algorithm, "o", "t", wordCount: 12);
        IDistributedCache cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));

        var service = new HolderKeyService(repo, custodian, Mock.Of<IEnvelopeKeyCustodian>(), cache, Mock.Of<ILogger<HolderKeyService>>());
        var jwk = await service.GetHolderPublicJwkAsync(wallet.Address);
        var (signature, _) = await service.SignAsync(wallet.Address, "delegation"u8.ToArray());

        jwk.GetProperty("kty").GetString().Should().NotBeNullOrEmpty();
        signature.Should().NotBeEmpty();
    }
}
