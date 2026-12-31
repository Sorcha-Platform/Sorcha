// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Xunit;

namespace Sorcha.Cryptography.Tests.Utilities;

/// <summary>
/// SEC-016 T011: behaviour of <see cref="AlgorithmRegistry"/>. Sizes are asserted against real
/// <see cref="CryptoModule"/> output, not against the baseline document.
/// </summary>
public class AlgorithmRegistryTests
{
    private static readonly CryptoModule Crypto = new();

    public static TheoryData<WalletNetworks> AllNetworks()
    {
        var data = new TheoryData<WalletNetworks>();
        foreach (var network in Enum.GetValues<WalletNetworks>())
        {
            data.Add(network);
        }

        return data;
    }

    public static TheoryData<string, WalletNetworks> AllNamesAndAliases()
    {
        var data = new TheoryData<string, WalletNetworks>();
        foreach (var descriptor in AlgorithmRegistry.All)
        {
            data.Add(descriptor.CanonicalName, descriptor.Network);
            foreach (var alias in descriptor.Aliases)
            {
                data.Add(alias, descriptor.Network);
            }
        }

        return data;
    }

    [Fact]
    public void All_EveryWalletNetworksMember_HasExactlyOneDescriptor()
    {
        // Reflection-driven: a new WalletNetworks member without a descriptor fails here.
        var members = Enum.GetValues<WalletNetworks>();

        AlgorithmRegistry.All.Select(d => d.Network).Should().BeEquivalentTo(members);
        AlgorithmRegistry.All.Select(d => d.Network).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [MemberData(nameof(AllNetworks))]
    public void Resolve_Network_ReturnsDescriptorForThatNetwork(WalletNetworks network)
    {
        AlgorithmRegistry.Resolve(network).Network.Should().Be(network);
    }

    [Theory]
    [MemberData(nameof(AllNetworks))]
    public void CanonicalName_MatchesAlgorithmMapperToAlgorithmName(WalletNetworks network)
    {
        AlgorithmRegistry.Resolve(network).CanonicalName.Should().Be(AlgorithmMapper.ToAlgorithmName(network));
    }

    [Fact]
    public void CanonicalNames_AreTheExpectedLiterals()
    {
        AlgorithmRegistry.All.Select(d => d.CanonicalName).Should().Equal(
            "ED25519", "NISTP256", "RSA4096", "ML-DSA-65", "SLH-DSA-128s", "ML-KEM-768", "SLH-DSA-192s");
    }

    [Theory]
    [MemberData(nameof(AllNamesAndAliases))]
    public void Resolve_EveryNameAndAlias_ResolvesToSameDescriptorAsCanonicalName(string name, WalletNetworks network)
    {
        var canonical = AlgorithmRegistry.Resolve(AlgorithmRegistry.Resolve(network).CanonicalName);

        AlgorithmRegistry.Resolve(name).Should().BeSameAs(canonical);
        AlgorithmRegistry.Resolve(name.ToLowerInvariant()).Should().BeSameAs(canonical);
        AlgorithmRegistry.Resolve(name.ToUpperInvariant()).Should().BeSameAs(canonical);
    }

    [Theory]
    [InlineData("NIST-P256")]
    [InlineData("P-256")]
    [InlineData("P256")]
    [InlineData("ECDSA-P256")]
    [InlineData("ES256")]
    [InlineData("RSA-4096")]
    [InlineData("RSA")]
    [InlineData("ML_DSA_65")]
    [InlineData("SLH_DSA_128s")]
    [InlineData("SLH_DSA_192s")]
    [InlineData("ML_KEM_768")]
    [InlineData("MLDSA65")]
    [InlineData("SLHDSA128S")]
    [InlineData("SLHDSA192S")]
    [InlineData("MLKEM768")]
    public void Resolve_RequiredLegacySpelling_Resolves(string name)
    {
        AlgorithmRegistry.TryResolve(name, out var descriptor).Should().BeTrue();
        descriptor.Should().NotBeNull();
    }

    [Fact]
    public void Resolve_EveryNameAlgorithmMapperAccepts_ResolvesToTheSameNetwork()
    {
        // AlgorithmMapper's documented accepted set (its own XML doc list).
        string[] mapperNames =
        [
            "ED25519", "NISTP256", "NIST-P256", "P-256", "P256", "ECDSA-P256", "ES256",
            "RSA4096", "RSA-4096", "RSA", "ML-DSA-65", "MLDSA65", "SLH-DSA-128S", "SLHDSA128S",
            "SLH-DSA-192S", "SLHDSA192S", "ML-KEM-768", "MLKEM768"
        ];

        foreach (var name in mapperNames)
        {
            AlgorithmMapper.TryParseAlgorithm(name, out var mapped).Should().BeTrue(name);
            AlgorithmRegistry.Resolve(name).Network.Should().Be(mapped, name);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("BOGUS")]
    [InlineData("0")]
    [InlineData("16")]
    [InlineData("1")]
    [InlineData("0x10")]
    [InlineData(" ED25519 ")]
    [InlineData("ED25519,NISTP256")]
    [InlineData("ML-DSA-44")]
    [InlineData("SECP256K1")]
    public void Resolve_InvalidName_ThrowsUnknownAlgorithmException(string name)
    {
        var act = () => AlgorithmRegistry.Resolve(name);

        act.Should().Throw<UnknownAlgorithmException>().Which.AlgorithmName.Should().Be(name);
    }

    [Fact]
    public void Resolve_NullName_ThrowsUnknownAlgorithmException()
    {
        var act = () => AlgorithmRegistry.Resolve((string)null!);

        act.Should().Throw<UnknownAlgorithmException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("BOGUS")]
    [InlineData("0")]
    [InlineData("16")]
    public void TryResolve_InvalidName_ReturnsFalseAndNullNotAnEd25519Default(string? name)
    {
        AlgorithmRegistry.TryResolve(name, out var descriptor).Should().BeFalse();
        descriptor.Should().BeNull();
    }

    [Theory]
    [InlineData((byte)0x03)]
    [InlineData((byte)0x07)]
    [InlineData((byte)0x0F)]
    [InlineData((byte)0x14)]
    [InlineData((byte)0xFF)]
    public void Resolve_UndefinedNetwork_ThrowsUnknownAlgorithmException(byte value)
    {
        var act = () => AlgorithmRegistry.Resolve((WalletNetworks)value);

        act.Should().Throw<UnknownAlgorithmException>().Which.Network.Should().Be((WalletNetworks)value);
    }

    [Fact]
    public void RequirePurpose_KemUsedToSign_ThrowsPurposeMismatch()
    {
        var kem = AlgorithmRegistry.Resolve(WalletNetworks.ML_KEM_768);

        var act = () => AlgorithmRegistry.RequirePurpose(kem, AlgorithmPurpose.Sign);

        act.Should().Throw<AlgorithmPurposeMismatchException>()
            .Which.RequiredPurpose.Should().Be(AlgorithmPurpose.Sign);
    }

    [Theory]
    [InlineData(WalletNetworks.ML_DSA_65)]
    [InlineData(WalletNetworks.SLH_DSA_128s)]
    [InlineData(WalletNetworks.SLH_DSA_192s)]
    public void RequirePurpose_SignatureAlgorithmUsedToWrap_ThrowsPurposeMismatch(WalletNetworks network)
    {
        var act = () => AlgorithmRegistry.RequirePurpose(
            AlgorithmRegistry.Resolve(network), AlgorithmPurpose.KeyEncapsulation);

        act.Should().Throw<AlgorithmPurposeMismatchException>()
            .Which.Algorithm.Network.Should().Be(network);
    }

    [Fact]
    public void RequirePurpose_MatchingPurpose_ReturnsSameDescriptor()
    {
        var mlDsa = AlgorithmRegistry.Resolve(WalletNetworks.ML_DSA_65);
        var mlKem = AlgorithmRegistry.Resolve(WalletNetworks.ML_KEM_768);

        AlgorithmRegistry.RequirePurpose(mlDsa, AlgorithmPurpose.Sign).Should().BeSameAs(mlDsa);
        AlgorithmRegistry.RequirePurpose(mlKem, AlgorithmPurpose.KeyEncapsulation).Should().BeSameAs(mlKem);
    }

    [Fact]
    public void RequirePurpose_None_ThrowsArgumentException()
    {
        var act = () => AlgorithmRegistry.RequirePurpose(
            AlgorithmRegistry.Resolve(WalletNetworks.ED25519), AlgorithmPurpose.None);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Status_EveryAlgorithmIsAcceptable_NothingChangesStatusInThisPr()
    {
        AlgorithmRegistry.All.Should().OnlyContain(d => d.Status == AlgorithmStatus.Acceptable);
    }

    [Fact]
    public void Purpose_PqcSignersSignOnly_KemWrapsOnly_ClassicalDoBoth()
    {
        // Pins what CryptoModule does today: the classical algorithms both sign and wrap.
        foreach (var d in AlgorithmRegistry.All)
        {
            var expected = d.Network switch
            {
                WalletNetworks.ML_DSA_65 or WalletNetworks.SLH_DSA_128s or WalletNetworks.SLH_DSA_192s
                    => AlgorithmPurpose.Sign,
                WalletNetworks.ML_KEM_768 => AlgorithmPurpose.KeyEncapsulation,
                _ => AlgorithmPurpose.Sign | AlgorithmPurpose.KeyEncapsulation
            };
            d.Purpose.Should().Be(expected, d.CanonicalName);
        }
    }

    [Theory]
    [MemberData(nameof(AllNetworks))]
    public async Task Sizes_KeyGeneration_MatchRealCryptoModuleOutput(WalletNetworks network)
    {
        var descriptor = AlgorithmRegistry.Resolve(network);

        var result = await Crypto.GenerateKeySetAsync(network);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value!.PublicKey.Key!.Length.Should().Be(descriptor.PublicKeyBytes);
        if (descriptor.StoredPrivateKeyBytesIsNominal)
        {
            // DER-encoded (RSA): length varies by a few bytes between keys.
            result.Value.PrivateKey.Key!.Length.Should().BeInRange(
                descriptor.StoredPrivateKeyBytes - 8, descriptor.StoredPrivateKeyBytes + 8);
        }
        else
        {
            result.Value.PrivateKey.Key!.Length.Should().Be(descriptor.StoredPrivateKeyBytes);
        }
    }

    [Theory]
    [MemberData(nameof(AllNetworks))]
    public async Task Sizes_SignatureOrCiphertext_MatchRealCryptoModuleOutput(WalletNetworks network)
    {
        var descriptor = AlgorithmRegistry.Resolve(network);
        var keys = (await Crypto.GenerateKeySetAsync(network)).Value!;

        if (descriptor.Purpose.HasFlag(AlgorithmPurpose.Sign))
        {
            var hash = SHA256.HashData("sorcha-sec016-registry"u8.ToArray());
            var signature = await Crypto.SignAsync(hash, (byte)network, keys.PrivateKey.Key!);

            signature.IsSuccess.Should().BeTrue(signature.ErrorMessage);
            signature.Value!.Length.Should().Be(descriptor.SignatureOrCiphertextBytes);
        }
        else
        {
            // KEM-only: the descriptor holds the raw KEM ciphertext length, not the wrapped-key length.
            using var kem = new PqcEncapsulationProvider();
            var encapsulation = kem.Encapsulate(keys.PublicKey.Key!);

            encapsulation.IsSuccess.Should().BeTrue(encapsulation.ErrorMessage);
            encapsulation.Value!.Ciphertext.Length.Should().Be(descriptor.SignatureOrCiphertextBytes);
            encapsulation.Value.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(AllNetworks))]
    public async Task Sizes_WrappedKey_MatchRealEncryptAsyncOutputFor32BytePayloadKey(WalletNetworks network)
    {
        var descriptor = AlgorithmRegistry.Resolve(network);
        var keys = (await Crypto.GenerateKeySetAsync(network)).Value!;
        var payloadKey = RandomNumberGenerator.GetBytes(32);

        var wrapped = await Crypto.EncryptAsync(payloadKey, (byte)network, keys.PublicKey.Key!);

        if (descriptor.WrappedKeyBytes is { } expected)
        {
            descriptor.Purpose.Should().HaveFlag(AlgorithmPurpose.KeyEncapsulation);
            wrapped.IsSuccess.Should().BeTrue(wrapped.ErrorMessage);
            wrapped.Value!.Length.Should().Be(expected);
        }
        else
        {
            descriptor.Purpose.Should().NotHaveFlag(AlgorithmPurpose.KeyEncapsulation);
            wrapped.IsSuccess.Should().BeFalse("a sign-only algorithm cannot wrap a key");
        }
    }

    [Theory]
    [MemberData(nameof(AllNetworks))]
    public async Task RecoverableFromPhrase_MatchesWhetherSeededKeyGenerationIsDeterministic(WalletNetworks network)
    {
        var descriptor = AlgorithmRegistry.Resolve(network);
        var seed = RandomNumberGenerator.GetBytes(64);

        var first = await Crypto.GenerateKeySetAsync(network, seed);
        var second = await Crypto.GenerateKeySetAsync(network, (byte[])seed.Clone());

        if (descriptor.RecoverableFromPhrase)
        {
            first.IsSuccess.Should().BeTrue(first.ErrorMessage);
            second.IsSuccess.Should().BeTrue(second.ErrorMessage);
            first.Value!.PublicKey.Key.Should().Equal(second.Value!.PublicKey.Key);
        }
        else
        {
            first.IsSuccess.Should().BeFalse("RSA-4096 refuses a seed (#1689)");
            first.Status.Should().Be(CryptoStatus.InvalidParameter);
        }
    }
}
