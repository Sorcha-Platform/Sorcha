// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;

namespace Sorcha.Blueprint.Service.Tests.Helpers;

/// <summary>
/// A real Ed25519 wallet address and its public key. SEC-016 PR 8 review (B): the sender wraps to a
/// register-resolved signing key only if it encodes to the wallet address, so a fixture's recipient
/// must be a real pair — a random key under a made-up address is exactly what is now refused.
/// </summary>
internal static class RealWalletKeys
{
    public static (string Address, byte[] PublicKey) Ed25519()
    {
        var keys = new CryptoModule().GenerateKeySetAsync(WalletNetworks.ED25519).GetAwaiter().GetResult().Value;
        var address = new WalletUtilities().PublicKeyToWallet(keys.PublicKey.Key!, (byte)WalletNetworks.ED25519)!;
        return (address, keys.PublicKey.Key!);
    }
}
