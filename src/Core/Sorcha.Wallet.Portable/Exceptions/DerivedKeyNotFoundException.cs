// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Wallet.Core.Exceptions;

/// <summary>
/// The wallet holds no stored key for a derivation context (SEC-016 D5 = A). Purpose keys are
/// derived only while the recovery phrase is in hand, so the remedy is to enter the phrase again,
/// never to derive the key from something else. The message names the wallet and the context and
/// carries no key material.
/// </summary>
public class DerivedKeyNotFoundException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="walletAddress">The wallet that was asked to sign.</param>
    /// <param name="derivationContext">The context (or raw path) that was requested.</param>
    public DerivedKeyNotFoundException(string walletAddress, string derivationContext)
        : base($"Wallet {walletAddress} holds no key for derivation context '{derivationContext}'. "
            + "Purpose keys are derived only while the recovery phrase is in hand (at create or restore); "
            + "they are never derived from the wallet's primary key.")
    {
        WalletAddress = walletAddress;
        DerivationContext = derivationContext;
    }

    /// <summary>The wallet that was asked to sign.</summary>
    public string WalletAddress { get; }

    /// <summary>The context (or raw path) that was requested.</summary>
    public string DerivationContext { get; }
}
