// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Xunit;

namespace Sorcha.Cryptography.Tests.Unit.Pqc.Acvp;

/// <summary>Which layer an ACVP case is run against.</summary>
public enum AcvpLayer
{
    /// <summary>Run through Sorcha's own wrapper (<c>PqcSignatureProvider</c> / <c>PqcEncapsulationProvider</c>).</summary>
    Wrapper,

    /// <summary>Run through the BouncyCastle primitive the wrapper calls, because the wrapper cannot express the case.</summary>
    Primitive,

    /// <summary>Not run. The reason is always stated.</summary>
    Skipped,
}

/// <summary>The disposition of one ACVP case and why.</summary>
public sealed record AcvpDisposition(AcvpLayer Layer, string Reason);

/// <summary>
/// The ONE classifier deciding, per tcId, what is run and at which layer. Every theory selects its
/// cases through it, and <see cref="AcvpCoverageReportTests"/> enumerates every case in every vendored
/// file through it, so nothing is filtered out silently: a case is run, or skipped with a reason.
/// </summary>
public static class AcvpClassifier
{
    public const string HedgedSkip = "hedged (vector supplies rnd): the wrapper only signs deterministically";
    public const string InternalSkip = "internal interface (ML-DSA.Sign_internal / external mu): the wrapper exposes only the external interface";
    public const string PreHashSkip = "pre-hash (HashML-DSA): the wrapper has no HashML-DSA entry point - it signs the message bytes directly";
    public const string EmptyMessageSkip = "empty message: the wrapper rejects empty data before signing";
    public const string ContextPrimitive = "non-empty context: the wrapper has no context parameter, so run through BouncyCastle MLDsaSigner + ParametersWithContext";
    public const string WrapperPure = "deterministic, external, pure, empty context: exactly what the wrapper does";
    public const string WrapperPureVerify = "external, pure, empty context: exactly what the wrapper verifies";
    public const string DsaKeyGenPrimitive = "seed -> (pk, sk) through MLDsaPrivateKeyParameters.FromSeed; the wrapper's seeded entry point HKDF-expands its input first, so it cannot take a raw FIPS 204 seed. Wrapper sign/verify is then run on the resulting keys";
    public const string KemKeyGenPrimitive = "(d, z) -> (ek, dk) through MLKemPrivateKeyParameters.FromSeed(d||z); the wrapper's seeded entry point HKDF-expands its input first, so it cannot take a raw FIPS 203 seed";
    public const string EncapPrimitive = "encapsulation with injected m: the wrapper's Encapsulate draws its own randomness, so run through BouncyCastle MLKemEncapsulator with a fixed SecureRandom";
    public const string DecapWrapper = "decapsulation (valid and implicit-rejection) through PqcEncapsulationProvider.Decapsulate";
    public const string DkCheckWrapper = "decapsulation key check: PqcEncapsulationProvider.Decapsulate must refuse a dk the vector rejects";
    public const string EkCheckWrapper = "encapsulation key check: PqcEncapsulationProvider.Encapsulate must refuse an ek the vector rejects";

    public static AcvpDisposition Classify(string vectorSet, AcvpCase c) => vectorSet switch
    {
        AcvpVectorSet.MlDsaKeyGen => new(AcvpLayer.Primitive, DsaKeyGenPrimitive),
        AcvpVectorSet.MlDsaSigGen => ClassifySignature(c, signing: true),
        AcvpVectorSet.MlDsaSigVer => ClassifySignature(c, signing: false),
        AcvpVectorSet.MlKemKeyGen => new(AcvpLayer.Primitive, KemKeyGenPrimitive),
        AcvpVectorSet.MlKemEncapDecap => c.GroupString("function") switch
        {
            "encapsulation" => new(AcvpLayer.Primitive, EncapPrimitive),
            "decapsulation" => new(AcvpLayer.Wrapper, DecapWrapper),
            "decapsulationKeyCheck" => new(AcvpLayer.Wrapper, DkCheckWrapper),
            "encapsulationKeyCheck" => new(AcvpLayer.Wrapper, EkCheckWrapper),
            var f => throw new InvalidDataException($"unclassified ML-KEM function '{f}' (tgId {c.TgId})"),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(vectorSet), vectorSet, "unclassified vector set"),
    };

    private static AcvpDisposition ClassifySignature(AcvpCase c, bool signing)
    {
        // Field meanings from the ACVP ML-DSA spec: sigGen groups carry `deterministic`; both carry
        // `signatureInterface` (internal|external); external groups carry `preHash` (pure|preHash);
        // internal groups carry `externalMu`; external test cases carry `context`.
        if (signing && c.GroupBool("deterministic") != true)
            return new(AcvpLayer.Skipped, HedgedSkip);

        switch (c.GroupString("signatureInterface"))
        {
            case "internal":
                return new(AcvpLayer.Skipped, InternalSkip);
            case "external":
                break;
            case var i:
                throw new InvalidDataException($"unclassified signatureInterface '{i}' (tgId {c.TgId})");
        }

        switch (c.GroupString("preHash"))
        {
            case "preHash":
                return new(AcvpLayer.Skipped, PreHashSkip);
            case "pure":
                break;
            case var p:
                throw new InvalidDataException($"unclassified preHash '{p}' (tgId {c.TgId})");
        }

        if (c.Prompt.GetProperty("message").GetString()!.Length == 0)
            return new(AcvpLayer.Skipped, EmptyMessageSkip);

        var context = c.Prompt.GetProperty("context").GetString()!;
        if (context.Length != 0)
            return new(AcvpLayer.Primitive, ContextPrimitive);

        return new(AcvpLayer.Wrapper, signing ? WrapperPure : WrapperPureVerify);
    }

    /// <summary>xUnit member data: the tcIds of a vector set that run at a given layer.</summary>
    public static TheoryData<int> TcIds(string vectorSet, AcvpLayer layer, string? function = null)
    {
        var data = new TheoryData<int>();
        foreach (var c in AcvpVectorSet.Load(vectorSet))
        {
            if (function is not null && c.GroupString("function") != function)
                continue;
            if (Classify(vectorSet, c).Layer == layer)
                data.Add(c.TcId);
        }
        return data;
    }
}
