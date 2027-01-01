// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Wallet.Core.Domain.Enums;

/// <summary>
/// Lifecycle status of a wallet's envelope-encryption key (SEC-016 design §3.1, §3.5).
/// </summary>
/// <remarks>
/// Stored as its name. A key is never deleted while the ledger may hold wraps to it: rotation moves
/// the old version to <see cref="DecryptOnly"/>.
/// </remarks>
public enum EncryptionKeyStatus
{
    /// <summary>The current key: published, wrapped to, and decrypting.</summary>
    Active = 0,

    /// <summary>A superseded version: still decrypts what was wrapped to it, never published as current.</summary>
    DecryptOnly = 1,

    /// <summary>Fully disabled: neither published nor used to decrypt.</summary>
    Revoked = 2
}
