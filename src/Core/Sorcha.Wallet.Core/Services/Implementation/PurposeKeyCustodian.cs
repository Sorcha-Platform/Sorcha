// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.ValueObjects;
using Sorcha.Wallet.Core.Exceptions;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;

namespace Sorcha.Wallet.Core.Services.Implementation;

/// <summary>
/// The plan used when no host supplies one: the four ledger purpose keys (slots 100-103), each with
/// the wallet's own algorithm. These are the contexts <see cref="WalletManager"/>'s sign path serves.
/// </summary>
/// <remarks>
/// The Wallet Service registers a wider plan that adds the HAIP / holder co-keys (slots 105, 106,
/// 108, 109). Those use a classical algorithm at an external boundary, a rule that lives with the
/// boundary code in the Wallet Service and not here.
/// </remarks>
public sealed class LedgerPurposeKeyPlan : IPurposeKeyPlan
{
    /// <summary>The ledger contexts, in slot order.</summary>
    public static IReadOnlyList<string> Contexts { get; } =
    [
        SorchaDerivationPaths.RegisterAttestation,
        SorchaDerivationPaths.RegisterControl,
        SorchaDerivationPaths.DocketSigning,
        SorchaDerivationPaths.BlueprintPublish,
    ];

    /// <inheritdoc />
    public IReadOnlyList<PurposeKeySpec> For(string walletAlgorithm)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAlgorithm);
        return Contexts
            .Select(c => new PurposeKeySpec(c, SorchaDerivationPaths.ResolvePath(c), walletAlgorithm))
            .ToList();
    }
}

/// <summary>
/// Default <see cref="IPurposeKeyCustodian"/> (SEC-016 decision D5 = A).
/// </summary>
/// <remarks>
/// <para>
/// <b>The seed input is the 64-byte BIP39 PBKDF2 seed</b> (<see cref="Mnemonic.DeriveBip39Seed"/>), fed
/// once to <c>ExtKey.CreateFromSeed</c> and derived at the context's path. That is the chain the
/// genesis ceremony uses (<c>mnemonic.DeriveExtKey().Derive(path)</c>), so a validator imported from
/// its ceremony phrase signs with the key in the genesis roster. It is deliberately NOT the input the
/// primary key uses (<see cref="IKeyManagementService.DeriveMasterKeyAsync"/>, one HMAC further on);
/// changing the primary key's input would move every wallet address.
/// </para>
/// <para>
/// <b>Never the leaf.</b> Deriving a purpose key from the wallet's primary private key fails for
/// ML-DSA-65 and SLH-DSA-192s, whose keys are not valid BIP32 seeds (research F2), and gives a
/// restored wallet different purpose keys from the original (F3).
/// </para>
/// </remarks>
public sealed class PurposeKeyCustodian : IPurposeKeyCustodian
{
    private readonly IKeyManagementService _keyManagement;
    private readonly IWalletRepository _repository;
    private readonly IPurposeKeyPlan _plan;
    private readonly ILogger<PurposeKeyCustodian> _logger;

    /// <summary>Creates the custodian.</summary>
    /// <param name="keyManagement">Derivation and private-key encryption.</param>
    /// <param name="repository">Where the keys are stored.</param>
    /// <param name="plan">Which contexts a wallet holds; <see cref="LedgerPurposeKeyPlan"/> when null.</param>
    /// <param name="logger">Logger. Never given key material.</param>
    public PurposeKeyCustodian(
        IKeyManagementService keyManagement,
        IWalletRepository repository,
        IPurposeKeyPlan? plan = null,
        ILogger<PurposeKeyCustodian>? logger = null)
    {
        _keyManagement = keyManagement ?? throw new ArgumentNullException(nameof(keyManagement));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _plan = plan ?? new LedgerPurposeKeyPlan();
        _logger = logger ?? NullLogger<PurposeKeyCustodian>.Instance;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WalletDerivedKey>> DeriveAsync(
        string walletAddress,
        string walletAlgorithm,
        Mnemonic mnemonic,
        string? passphrase,
        string encryptionKeyId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAlgorithm);
        ArgumentNullException.ThrowIfNull(mnemonic);
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptionKeyId);

        var specs = _plan.For(walletAlgorithm);
        var rows = new List<WalletDerivedKey>(specs.Count);
        var seed = mnemonic.DeriveBip39Seed(passphrase);
        try
        {
            foreach (var spec in specs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (privateKey, publicKey) = await _keyManagement.DeriveKeyAtPathAsync(
                    seed, new DerivationPath(spec.Path), spec.Algorithm);
                try
                {
                    var (encrypted, keyId) = await _keyManagement.EncryptPrivateKeyAsync(privateKey, encryptionKeyId);
                    rows.Add(new WalletDerivedKey
                    {
                        WalletAddress = walletAddress,
                        DerivationContext = spec.Context,
                        DerivationPath = CanonicalPath(spec.Path),
                        Algorithm = spec.Algorithm,
                        PublicKey = Convert.ToBase64String(publicKey),
                        EncryptedPrivateKey = encrypted,
                        EncryptionKeyId = keyId,
                        CreatedAt = DateTime.UtcNow
                    });
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(privateKey);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        _logger.LogInformation(
            "Derived {Count} purpose keys for wallet {Address} from its recovery phrase",
            rows.Count, walletAddress);
        return rows;
    }

    /// <inheritdoc />
    public async Task<PurposeKeyMaterial> GetAsync(
        string walletAddress,
        string contextOrPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextOrPath);

        var row = await FindAsync(walletAddress, contextOrPath, cancellationToken);

        var privateKey = await _keyManagement.DecryptPrivateKeyAsync(row.EncryptedPrivateKey, row.EncryptionKeyId);
        return new PurposeKeyMaterial(
            privateKey,
            Convert.FromBase64String(row.PublicKey),
            row.Algorithm,
            row.DerivationContext,
            row.DerivationPath);
    }

    /// <inheritdoc />
    public async Task<PurposeKeyPublic> GetPublicKeyAsync(
        string walletAddress,
        string contextOrPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextOrPath);

        var row = await FindAsync(walletAddress, contextOrPath, cancellationToken);
        return new PurposeKeyPublic(
            Convert.FromBase64String(row.PublicKey), row.Algorithm, row.DerivationContext, row.DerivationPath);
    }

    private async Task<WalletDerivedKey> FindAsync(string walletAddress, string contextOrPath, CancellationToken cancellationToken)
    {
        // A sorcha:* context resolves to its path (an unknown context throws ArgumentException, as
        // it always has); a raw BIP44 path is looked up as written, normalised by NBitcoin.
        var path = CanonicalPath(SorchaDerivationPaths.IsSystemPath(contextOrPath)
            ? SorchaDerivationPaths.ResolvePath(contextOrPath)
            : contextOrPath);

        return await _repository.GetDerivedKeyAsync(walletAddress, path, cancellationToken)
            ?? throw new DerivedKeyNotFoundException(walletAddress, contextOrPath);
    }

    /// <summary>
    /// One spelling per path, so a raw path finds the row a context stored (<c>m/44'/0'/0'/0/102</c>
    /// and <c>m/44h/0h/0h/0/102</c> are the same key). NBitcoin parses; the <c>m/</c> prefix is fixed.
    /// </summary>
    public static string CanonicalPath(string path)
    {
        var parsed = new DerivationPath(path).Path;
        return parsed.StartsWith("m/", StringComparison.Ordinal) ? parsed : "m/" + parsed;
    }
}
