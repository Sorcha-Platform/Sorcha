// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;

namespace Sorcha.Wallet.Service.Services.Implementation;

/// <summary>
/// The purpose keys a Wallet Service wallet holds, derived at create / restore and stored
/// (SEC-016 D5 = A). The one place that decides each context's algorithm, so derivation and every
/// consumer agree by construction.
/// </summary>
/// <remarks>
/// <para>The algorithms are the ones each context used before D5 = A, unchanged:</para>
/// <list type="bullet">
///   <item>Slots 100-103 (register attestation / control, docket signing, blueprint publish): the
///   wallet's own algorithm, read by <see cref="WalletManager"/>'s sign path.</item>
///   <item>Slots 105, 108, 109 (holder binding, citizen holder, citizen status signing): the wallet's
///   algorithm if classical, otherwise the classical co-key algorithm, because external HAIP
///   verifiers cannot read a PQC key.</item>
///   <item>Slot 106 (HAIP issuer signing): always the classical co-key algorithm.
///   <see cref="OrgIssuerCertKeyService"/> reads it for every non-P-256 wallet, Ed25519 included, and
///   <see cref="HaipIssuerCoKeyService"/> for every PQC wallet.</item>
/// </list>
/// <para>Not derived:</para>
/// <list type="bullet">
///   <item>Slot 104 (persona vault): not a BIP32 key. <see cref="PersonaCryptoService"/> derives it
///   with HKDF from the primary key.</item>
///   <item>Slot 107 (tenant CA signing): no consumer reads it.</item>
///   <item>Slot 110 (envelope encryption): not a signing key, so not a purpose key. It is derived by
///   <see cref="Sorcha.Wallet.Core.Services.Implementation.EnvelopeKeyCustodian"/> into its own table
///   (<c>WalletEncryptionKeys</c>), where no sign path can reach it (SEC-016 PR 8).</item>
/// </list>
/// </remarks>
public sealed class WalletServicePurposeKeyPlan : IPurposeKeyPlan
{
    private static readonly string[] CoKeyContexts =
    [
        SorchaDerivationPaths.CredentialHolderBinding,
        SorchaDerivationPaths.CitizenHolder,
        SorchaDerivationPaths.CitizenStatusSigning,
    ];

    private readonly LedgerPurposeKeyPlan _ledger = new();

    /// <inheritdoc />
    public IReadOnlyList<PurposeKeySpec> For(string walletAlgorithm)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAlgorithm);

        var coKeyAlgorithm = WalletAlgorithmClassification.ClassicalAlgorithms.Contains(walletAlgorithm)
            ? walletAlgorithm
            : WalletAlgorithmClassification.DefaultClassicalAlgorithm;

        var specs = new List<PurposeKeySpec>(_ledger.For(walletAlgorithm));
        specs.AddRange(CoKeyContexts.Select(c =>
            new PurposeKeySpec(c, SorchaDerivationPaths.ResolvePath(c), coKeyAlgorithm)));
        specs.Add(new PurposeKeySpec(
            SorchaDerivationPaths.HaipIssuerSigning,
            SorchaDerivationPaths.ResolvePath(SorchaDerivationPaths.HaipIssuerSigning),
            WalletAlgorithmClassification.DefaultClassicalAlgorithm));
        return specs;
    }
}
