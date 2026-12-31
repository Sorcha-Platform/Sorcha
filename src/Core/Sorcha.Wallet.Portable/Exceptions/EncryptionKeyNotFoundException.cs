// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Wallet.Core.Exceptions;

/// <summary>
/// The wallet holds no usable envelope-encryption key for the requested version (SEC-016). The key is
/// derived only while the recovery phrase is in hand, so the remedy is to enter the phrase again; it
/// is never answered with the signing key or a random key. Carries no key material.
/// </summary>
public class EncryptionKeyNotFoundException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="walletAddress">The wallet.</param>
    /// <param name="keyVersion">The requested version, or null for "the active key".</param>
    public EncryptionKeyNotFoundException(string walletAddress, int? keyVersion)
        : base(keyVersion is null
            ? $"Wallet {walletAddress} has no active envelope-encryption key."
            : $"Wallet {walletAddress} has no usable envelope-encryption key at version {keyVersion}. "
              + "Encryption keys are derived only while the recovery phrase is in hand (at create or restore).")
    {
        WalletAddress = walletAddress;
        KeyVersion = keyVersion;
    }

    /// <summary>The wallet.</summary>
    public string WalletAddress { get; }

    /// <summary>The requested version, or null for "the active key".</summary>
    public int? KeyVersion { get; }
}
