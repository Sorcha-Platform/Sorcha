// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Grpc.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Wallet.Service.GrpcServices;
using Sorcha.Wallet.Service.Protos;

namespace Sorcha.Wallet.Service.Tests.GrpcServices;

/// <summary>
/// SEC-016 PR 10, design §4.3: the gRPC <c>WalletAlgorithm</c> enum carries the post-quantum signing
/// algorithms, APPENDED with new tag numbers, and an algorithm it cannot carry is an error — never
/// <c>Unspecified</c>, which a caller cannot tell from "not set".
/// </summary>
public class WalletAlgorithmProtoContractTests
{
    [Fact]
    public void TagNumbers_AreAppendOnly()
    {
        // Wire values. Changing an existing number breaks every peer on the old proto.
        ((int)WalletAlgorithm.Unspecified).Should().Be(0);
        ((int)WalletAlgorithm.Ed25519).Should().Be(1);
        ((int)WalletAlgorithm.Nistp256).Should().Be(2);
        ((int)WalletAlgorithm.Rsa4096).Should().Be(3);
        ((int)WalletAlgorithm.MlDsa65).Should().Be(4);
        ((int)WalletAlgorithm.SlhDsa128S).Should().Be(5);
        ((int)WalletAlgorithm.SlhDsa192S).Should().Be(6);
        Enum.GetValues<WalletAlgorithm>().Should().HaveCount(7);
    }

    [Theory]
    [InlineData("ED25519", WalletAlgorithm.Ed25519)]
    [InlineData("NISTP256", WalletAlgorithm.Nistp256)]
    [InlineData("P-256", WalletAlgorithm.Nistp256)]
    [InlineData("RSA4096", WalletAlgorithm.Rsa4096)]
    [InlineData("ML-DSA-65", WalletAlgorithm.MlDsa65)]
    [InlineData("ML_DSA_65", WalletAlgorithm.MlDsa65)]
    [InlineData("SLH-DSA-128s", WalletAlgorithm.SlhDsa128S)]
    [InlineData("SLH-DSA-192s", WalletAlgorithm.SlhDsa192S)]
    public void WalletAlgorithm_MapsToItsProtoValue(string walletAlgorithm, WalletAlgorithm expected)
    {
        WalletGrpcService.ConvertAlgorithmToProto(walletAlgorithm).Should().Be(expected);
    }

    [Theory]
    [InlineData("ML-KEM-768")]
    [InlineData("NOT-AN-ALGORITHM")]
    [InlineData("")]
    public void UnmappableAlgorithm_IsAnError_NotUnspecified(string walletAlgorithm)
    {
        var act = () => WalletGrpcService.ConvertAlgorithmToProto(walletAlgorithm);

        act.Should().Throw<RpcException>().Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
    }

    [Theory]
    [InlineData(WalletAlgorithm.Ed25519, WalletNetworks.ED25519)]
    [InlineData(WalletAlgorithm.Nistp256, WalletNetworks.NISTP256)]
    [InlineData(WalletAlgorithm.Rsa4096, WalletNetworks.RSA4096)]
    [InlineData(WalletAlgorithm.MlDsa65, WalletNetworks.ML_DSA_65)]
    [InlineData(WalletAlgorithm.SlhDsa128S, WalletNetworks.SLH_DSA_128s)]
    [InlineData(WalletAlgorithm.SlhDsa192S, WalletNetworks.SLH_DSA_192s)]
    public void ProtoValue_MapsToItsNetwork(WalletAlgorithm proto, WalletNetworks expected)
    {
        WalletGrpcService.ConvertProtoToNetwork(proto).Should().Be(expected);
    }

    [Theory]
    [InlineData(WalletAlgorithm.Unspecified)]
    [InlineData((WalletAlgorithm)99)]
    public void UnspecifiedOrUnknownProtoValue_IsAnError(WalletAlgorithm proto)
    {
        var act = () => WalletGrpcService.ConvertProtoToNetwork(proto);

        act.Should().Throw<RpcException>().Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    [Fact]
    public void TheValidatorsCopyOfTheProto_IsIdentical()
    {
        // Two copies of wallet_service.proto generate the client (Validator) and the server (Wallet).
        // A value appended to one and not the other is silently unknown on the other side.
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Sorcha.sln")))
            root = Path.GetDirectoryName(root);
        root.Should().NotBeNull("the test must find the repository root");

        var wallet = File.ReadAllText(Path.Combine(root!, "src", "Services", "Sorcha.Wallet.Service", "Protos", "wallet_service.proto"));
        var validator = File.ReadAllText(Path.Combine(root!, "src", "Services", "Sorcha.Validator.Service", "Protos", "wallet_service.proto"));

        validator.ReplaceLineEndings().Should().Be(wallet.ReplaceLineEndings());
    }
}
