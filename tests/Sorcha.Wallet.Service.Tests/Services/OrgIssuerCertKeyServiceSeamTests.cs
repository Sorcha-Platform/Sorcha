// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;

using FluentAssertions;

using Microsoft.Extensions.Logging;

using Moq;

using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using Sorcha.Wallet.Service.Services.Interfaces;

using Xunit;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// Seam test for the HaipCoKey path in <see cref="OrgIssuerCertKeyService"/> (Feature 181 US4/US5).
/// Unlike <see cref="OrgIssuerCertKeyServiceTests"/>, which mocks the key source, this one creates the
/// wallet through the REAL <see cref="WalletManager"/> with the Wallet Service's real
/// <see cref="WalletServicePurposeKeyPlan"/>, a real <see cref="KeyManagementService"/>,
/// <see cref="CryptoModule"/> and <see cref="LocalEncryptionProvider"/>. So the join it proves is the
/// whole one: the ES256 key stored at slot 106 when the wallet was created is the key the cert rail
/// resolves and signs with.
/// </summary>
/// <remarks>
/// <para>
/// History: this used to encrypt a raw 32-byte "master key" and let the service derive the co-key from
/// it (the leaf). SEC-016 D5 = A removed that derivation: for an ML-DSA-65 org the leaf is a 4,032-byte
/// key NBitcoin refuses as a BIP32 seed (research F2), so a PQC org could never get a cert key. The
/// ML-DSA-65 case below is the regression for that.
/// </para>
/// <para>
/// Still pinned: <see cref="OrgIssuerCertKeyService"/>'s catch-and-log turns any failure into "not
/// eligible", so a mismatch between the "ES256" name the plan stores and the aliases
/// <c>AlgorithmMapper</c> accepts (#1687), or a non-deterministic P-256 derivation (#1679), would make
/// every org silently ineligible instead of failing loudly. Both are covered by the round trip.
/// </para>
/// </remarks>
public class OrgIssuerCertKeyServiceSeamTests
{
    [Theory]
    [InlineData("ED25519")]
    [InlineData("ML-DSA-65")]
    public async Task Resolve_OrgWalletCreatedNormally_SignsWithItsStoredHaipCoKey(string algorithm)
    {
        // Arrange — the real create path, exactly as POST /api/v1/wallets wires it.
        var repository = new InMemoryWalletRepository();
        var crypto = new CryptoModule();
        var keyManagement = new KeyManagementService(
            new LocalEncryptionProvider(Mock.Of<ILogger<LocalEncryptionProvider>>()),
            crypto,
            new WalletUtilities(),
            Mock.Of<ILogger<KeyManagementService>>());
        var custodian = new PurposeKeyCustodian(keyManagement, repository, new WalletServicePurposeKeyPlan());
        var walletManager = new WalletManager(
            keyManagement,
            new TransactionService(crypto, new HashProvider(), Mock.Of<ILogger<TransactionService>>()),
            new DelegationService(repository, Mock.Of<ILogger<DelegationService>>()),
            repository,
            new InMemoryEventPublisher(Mock.Of<ILogger<InMemoryEventPublisher>>()),
            Mock.Of<ILogger<WalletManager>>(),
            Mock.Of<IRecoveryKeyService>(),
            purposeKeyCustodian: custodian);

        var (wallet, _) = await walletManager.CreateWalletAsync("Seam Org Wallet", algorithm, "org-seam", "tenant-seam", wordCount: 12);

        IOrgIssuerCertKeyService service = new OrgIssuerCertKeyService(
            repository, keyManagement, custodian, Mock.Of<ILogger<OrgIssuerCertKeyService>>());

        // Act — go through the public IOrgIssuerCertKeyService surface only.
        var resolution = await service.ResolveAsync(wallet.Address);

        // Assert — a real, usable P-256 key was found.
        resolution.Eligible.Should().BeTrue(
            "a {0}-primary org wallet is eligible via its stored HaipCoKey — {1}", algorithm, resolution.Reason);
        resolution.BoundKeySource.Should().Be("HaipCoKey");
        resolution.PublicKeySpki.Should().NotBeNull();

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(resolution.PublicKeySpki!, out _);
        var parameters = ecdsa.ExportParameters(false);
        parameters.Q.X!.Concat(parameters.Q.Y!).Should().HaveCount(64,
            "a P-256 public point is 32-byte X concatenated with 32-byte Y");

        // SignPreHashedAsync resolves AGAIN, independently (needPrivate: true). Its signature must verify
        // against the SPKI ResolveAsync returned: the stored private and public halves belong together.
        var digest = SHA256.HashData("seam-test-payload"u8.ToArray());
        var signature = await service.SignPreHashedAsync(wallet.Address, digest);
        ecdsa.VerifyHash(digest, signature).Should().BeTrue(
            "the stored HaipCoKey must sign with the same key ResolveAsync reported");
    }
}
