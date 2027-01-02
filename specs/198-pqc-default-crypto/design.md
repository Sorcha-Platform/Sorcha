# Design: SEC-016 — post-quantum default cryptography

**Status**: DRAFT — Phase 0 stops here. It changes consensus and key custody, so Stuart must approve
§9 before any code changes. Evidence is in `research.md`; requirements are in `spec.md`.

## 1. Target state

| Use | New keys and data | Classical afterwards |
|---|---|---|
| Wallet / action signatures (user, org, participant) | **ML-DSA-65** | Verify existing only |
| Validator, docket, vote, receipt, genesis, governance, system wallets | **ML-DSA-65** | Verify existing only |
| Per-recipient payload-key wrapping | **ML-KEM-768**, on a key **separate** from the signing key | Decrypt existing only |
| Conservative alternative signature | SLH-DSA-128s / -192s, selectable for **user and org wallets only** (signing takes 1.2–2 s) | n/a |
| HAIP / OpenID4VC, mdoc, passkeys, WebCrypto device keys, X.509 CA | Whatever the standard forces (ES256 / P-256), **boundary keys only** (research §7) | Boundary list |
| Ethereum secp256k1 | Unchanged, isolated | Never a trust anchor |
| BLS threshold, hand-built secp256k1 ZK and range proofs | **Removed** (D10, D11) | — |

**No hybrid by default.** Signatures are ML-DSA-65 alone, as NIST's default. The argument against hybrid,
for D9:
- Hybrid doubles verification work and complexity, and adds 64 bytes plus a second key per signature.
- The only hybrid code (`HybridVerifyAsync`) trusts an unbound witness key (research F9), and delegated
  hybrid is already refused (#1786).
- Hybrid protects against an ML-DSA break, and SLH-DSA is the platform's answer to that (algorithm
  diversity without composites).
- For key wrapping, NIST permits a classical scheme as one input to a composite with ML-KEM.
  - Cost: one X25519 key per wallet plus ~80 bytes per recipient.
  - Benefit: defence if ML-KEM falls before 2032.
  - Recommendation: **no**, but the wrap format (§3.3) carries a version and a list of components, so
    composites can be added later without a wire break.

## 2. Algorithm registry (Phase 1, shared with SEC-018)

`AlgorithmRegistry`, in `Sorcha.Cryptography` and built on `AlgorithmMapper`, is the only place that
knows names, aliases, purpose, status and sizes:

```
AlgorithmDescriptor {
  WalletNetworks Network;        // byte value, APPEND-ONLY, never renumber (it is in ws1/ws2 addresses)
  string CanonicalName;          // "ML-DSA-65"  (hyphenated — AlgorithmMapper's canonical form)
  string[] Aliases;              // "MLDSA65", "ML_DSA_65" (enum name: already on ledgers), ...
  Purpose  Purpose;              // Sign | KeyEncapsulation
  Status   Status;               // Preferred | Acceptable | Deprecated | LegacyVerifyOnly | Disabled
  int PublicKeyBytes, SignatureOrCiphertextBytes, StoredPrivateKeyBytes;
  bool RecoverableFromPhrase;    // false for RSA
}
```

- **Every** list in research F5 resolves through it: `ValidationEngine`, `TransactionValidator`,
  `CryptoPolicy.KnownAlgorithms`, `SignatureAlgorithmConverter`, `ActionExecutionService` recipient
  parsing, CLI, MCP, wallet `/verify`, `Multicodec`, the participant-schema enum (generated), and the
  gRPC proto mapping.
- Aliases include the legacy underscore spellings and `NIST-P256` / `RSA-4096` / `P-256`, because
  existing ledgers and genesis files hold them.
- **Status lives here only.** Moving Ed25519 from `Deprecated` to `LegacyVerifyOnly` after 2027-12-31
  is a one-line edit.
- **Fail closed.** `Resolve(name)` returns a descriptor or throws `UnknownAlgorithmException`. There is
  no `out` default. Missing or unknown is an error on every path in trap 4. A purpose mismatch (KEM
  used to sign, ML-DSA used to wrap) is a typed error.
- **Enum hazards.** Ed25519 = 0 in both `WalletNetworks` and `SignatureAlgorithm`. The values cannot be
  renumbered (ledger and addresses). Instead:
  - every deserialisation of `SignatureAlgorithm` from JSON **requires** the property (absent → error);
  - `SignatureAlgorithm` gains `SLH_DSA_192s` (appended);
  - a CI check rejects `default(WalletNetworks)` and `(WalletNetworks)0` outside the registry.
- **Defaults** come from two validated settings, and nothing else may hard-code one:
  - `Cryptography:DefaultSigningAlgorithm`, default `ML-DSA-65`;
  - `Cryptography:DefaultEncryptionAlgorithm`, default `ML-KEM-768`.

  Startup fails if either is unknown, has the wrong purpose, or is not `Preferred`/`Acceptable`.
  Phase 1 registers today's statuses (classical algorithms `Acceptable`) with today's default values.
  Phase 3 (PR 12) flips the defaults to ML-DSA-65 / ML-KEM-768 and marks Ed25519 and P-256
  `Deprecated` in the same change, so startup validation never forces a default the wallets can't yet
  use (F2, no KEM key, participant schema v1). Clients
  (UI, CLI, MCP, walkthroughs) send **no** algorithm and the server applies the default. Wallet create
  becomes optional-algorithm, which reverses today's `[Required]`, deliberately.

**Ownership with SEC-018.** SEC-016 Phase 1 builds the registry, in one PR, before anything else.
SEC-018 consumes it for policy enforcement. This avoids two registries (D1).

## 3. The signing / encryption key pair

### 3.1 Model

A wallet holds **one signing key** (as today) **plus one encryption key**:

| Key | Derivation | Algorithm | Stored |
|---|---|---|---|
| Signing (primary) | `m/44'/0'/0'/0/0` (unchanged) | Wallet algorithm (default ML-DSA-65) | `Wallet.PublicKey`, `EncryptedPrivateKey` (as today) |
| Purpose signing keys (slots 100–103, 105–109) | `m/44'/0'/0'/0/{slot}` from the **BIP39 seed**, derived **while the phrase is in hand** (create or restore) | Wallet algorithm, or ES256 for boundary co-keys | Each stored encrypted, as the primary key is (D5 = A; **no seed kept**) |
| **Encryption** | New context **`sorcha:envelope-encryption`**, slot **110**, `m/44'/0'/0'/0/110`, from the BIP39 seed at create or restore; HKDF info `"Sorcha PQC key generation v1\|ML-KEM-768"` (existing, versioned) | Default ML-KEM-768 | New `WalletEncryptionKey` row: wallet, algorithm, public key, encrypted private key, key version, status (Active / DecryptOnly / Revoked), created-at |

- **Different slot, different algorithm and different HKDF info**, so the keys are separate by
  construction. The signing key is never used to encrypt, and the KEM key never signs (the registry's
  purpose check enforces this).
- The new context follows CLAUDE.md §15: `EnvelopeEncryption` + `EnvelopeEncryptionPath` + a
  `ResolvePath` arm. The reflection tests and `check-derivation-contexts.ps1` cover it automatically.
- **Fix for F2 and F3: decision D5 = A, derive at creation and keep no seed.** Purpose and encryption
  keys must derive from the phrase, never from the leaf.
  - While the phrase is in hand (create or restore), derive the primary key, every purpose key the
    wallet's role needs, and the slot-110 encryption key. Store each encrypted, as the primary key is
    stored today, in a `WalletDerivedKey` table (context, algorithm, public key, encrypted private
    key).
  - Sign-with-derivation-path reads the stored key. It never re-derives from the leaf.
  - This honours "never store mnemonics" and Feature 060's intent that the service cannot read the
    master secret.
  - Cost: a purpose context added later needs the phrase re-entered for wallets created before it. A
    missing derived key is a typed error that names the context, never a fallback to the leaf.
  - Restored wallets currently store the BIP39 seed (`PersistMnemonicWalletAsync`). That changes to
    the same derive-and-store behaviour, and the stored seed is no longer written.
  - Pre-release, so the schema folds into Wallet `InitialCreate` (CLAUDE.md §19). Existing wallets
    keep the legacy-leaf branch for their history, and their purpose keys do not change.
  - Option B (store a service-encrypted seed) was rejected: it is mnemonic-equivalent custody.

### 3.2 Publication and discovery

- **Participant record v2.** Add `participant-record-v2.json`; do not edit v1, which is ledger
  contract. Each address entry gains:
  ```json
  "encryption": { "algorithm": "ML-KEM-768", "publicKey": "<b64>", "keyVersion": 1 }
  ```
  - The address enum is generated from the registry (Sign purpose, not Disabled).
  - The validator accepts v1 for history and requires v2 for new publications once D2 is on.
  - The signing `publicKey` must hash or encode to `walletAddress`. Today nothing checks this.
  - **The encryption key must be bound to the wallet.** It cannot hash to the address, so without a
    binding, whoever publishes a participant record could substitute their own KEM key and read that
    wallet's disclosures. Each `encryption` block therefore carries a **key-binding statement**:
    `sign_wallet(SHA-256("sorcha:encryption-key-binding:v1" ␟ walletAddress ␟ algorithm ␟ keyVersion ␟ kemPublicKey))`.
    The signature is made under the signing context `"sorcha:encryption-key-binding:v1"` (Ed25519ctx /
    FIPS 204 / 205 context); NIST P-256 cannot bind. See §10.
    The validator verifies it against the address's signing key and refuses the record otherwise.
    Senders and the resolver use only a bound key. F137 carried keys must carry the same statement, or
    they are refused.
- **Resolution.** `resolve-public-keys` returns the **encryption** key for the requested wallet, not the
  participant's primary address. `ActionExecutionService` takes the encryption key, never the signing
  key.
  - F137 `holder-keys` returns `encryptionPublicKey` = the KEM key, with algorithm `ML-KEM-768`.
  - Register invitations wrap to the org's KEM key.
- **Senders find the right key** by `(walletAddress, keyVersion)`. `wrappedKeys[].walletAddress` stays
  the **signing** wallet address (option A in research), so routing, notification, inbox and every
  reader stay unchanged. The Wallet Service selects the private key by the recorded algorithm and key
  version.

### 3.3 Wrap format (v2, omit-when-null additions)

```json
"wrappedKeys": [{ "walletAddress": "ws2…", "algorithm": "ML-KEM-768",
                  "encryptedKey": "<b64>", "wrapVersion": 2, "keyVersion": 1 }]
```

- **v2 wrap.** `K = HKDF-SHA256(ss, salt=∅, info="sorcha:wrap:v2|" + groupId + "|" + walletAddress)`,
  then XChaCha20-Poly1305 with `AAD = groupId‖walletAddress`.
  - This binds a wrapped key to its group and recipient (research F10).
  - It adds no bytes. The size stays 1,160.
- **Absent `wrapVersion` means v1.** v1 is today's construction, decrypt-only.
- **Decrypt dispatches on the recorded `algorithm`** through the registry, which accepts the legacy
  underscore names:
  - `ED25519` → the wallet's legacy signing key, via the X25519 conversion (decrypt-only path);
  - `ML_KEM_768` / `ML-KEM-768` → the wallet's encryption key.
- The X25519 conversion moves to a `LegacyEnvelopeDecryptor` with **no** encrypt path. The CI check
  forbids `EncryptED25519Async` and `EncryptNISTP256Async` outside it.

**As built (PR 9):**
- `Sorcha.Cryptography.Core.PayloadKeyWrap` is the one definition. The AAD is encoded as
  `UTF-8(groupId) ‖ 0x1F ‖ UTF-8(walletAddress)`; the unit separator makes the concatenation unambiguous,
  as in the binding digest. Both strings are the **recorded** ledger values, verbatim (recipients are
  deduplicated case-insensitively, so a re-cased address would not open). The recorded algorithm stays
  the enum spelling `ML_KEM_768`.
- Dispatch is on **(wrapVersion, algorithm)**. ML-KEM wraps written before PR 9 carry no `wrapVersion`
  (the KEM secret used directly, no context); they stay decryptable through the v1 path. Only v2 is
  produced for ML-KEM. An unknown `wrapVersion`, or a v2 wrap without its group, is refused.
- `LegacyEnvelopeDecryptor` holds the classical **decrypt** (Ed25519 sealed box, P-256 ECIES) and is on
  the boundary list as B11. The classical **encrypt** arms stay in `CryptoModule` (on the ratchet),
  because a register that opts into `AllowClassicalKeyWrap` (§3.4) must still be able to wrap to a
  classical key, and `PayloadManager` / `RecoveryKeyService` still call them. With the refusal policy
  (§3.4) in place, nothing under the default policy reaches them for a payload key.

### 3.4 Refusal, not downgrade

`ActionExecutionService` refuses when any disclosed recipient lacks an encryption key whose algorithm the
register's policy accepts for **new** wrapping. Default policy: PQC only.
- The error names each recipient.
- A register can opt in with `CryptoPolicy.AllowClassicalKeyWrap = true`, a governed policy change that
  is visible on the ledger.
- F7 (#1581, empty batch response) is fixed in the same PR. **Every** disclosed wallet must appear in
  the resolved set, or the submission is refused.
- There is never a plaintext fallthrough on a non-DevMode register.

**As built (PR 9):**
- `KeyWrapEligibility` (`Sorcha.Cryptography.Utilities`) is the one rule and its wording, shared by the
  action sender and register invitations. P-256 has its own reason, in one method
  (`P256HasNoEnvelopeKey`), next to `EncryptionKeyBinding.CanBind`.
- `CryptoPolicy.AllowClassicalKeyWrap` is omit-when-false, so no genesis or control payload moves. The
  sender reads it from `GET /api/registers/{id}/crypto-policy`; unreadable means false. No validator
  rule reads it, so it is **not** consensus-affecting.
- Under an opt-in, a classical key is still used only if it is the recipient's own (PR 8b's
  `IsKeyOfThisWallet`; the same rule now applies to F137 carried keys, PR 9b).
- The policy applies to sender-supplied `ExternalRecipientKeys` too (unbound by design, but a classical
  one is still a classical wrap).
- #1581 itself was closed by #1802. PR 9 also closes the last plaintext route: a non-DevMode register
  with disclosed data and no encryption result (no pipeline configured) is refused.
- An F137 issuance checks its delivery key before minting (`VAL_RUNTIME_CRED_007`).
- **Who may flip it (fixed in the PR 9 review).** Every route that makes the Register sign as the
  register's governance signer — `POST …/governance/crypto-policy`, `POST …/disable-dev-mode`,
  `POST …/governance/propose`, and the server-signed (ceremony Owner) path of
  `POST …/governance/proposals/{id}/approve` — now requires a platform-tier administrator of the
  signing organisation (`GovernanceSignerGate`: the caller's `org_id`, resolved to its wallet by the
  Tenant, must be the selected roster attestation's wallet; a ceremony-owned register needs a platform
  SystemAdmin). Before, "any authenticated user" could have the Register sign as the Owner. Not
  covered: `POST /api/registers/{id}/blueprints/publish` also signs as the Owner but is called by the
  Blueprint Service with a service token; it needs its own gate (the Blueprint Service's publish gate
  checks the caller's roster role before it calls). A one-way validator rule for the flag (like
  DevMode) remains an option; it would be consensus-affecting.
- `ExternalRecipientKeys` no longer override a verified key (register-resolved or carried): an external
  key for such a wallet must equal it. External keys stand in only for wallets with no resolvable entry.
- The legacy `POST /api/actions/` path (Wallet `/encrypt`, classical wrap to the wallet's signing key,
  no client calls it) is refused on a register that is neither DevMode nor opted in.

### 3.5 Rotation and recovery

- **Rotation (settled 2026-12-31: fixed path, version in the HKDF info; see spec "Second decision").** The obvious path, key version *v* at `m/44'/0'/{v-1}'/0/110`,
  breaks the reflection test that every context resolves under `m/44'/0'/0'/0/`. The alternative is to
  put the version in the HKDF info string at a fixed path. To be settled in the Phase 2 plan. Either
  way: publish the new key with a participant-record update, and mark the old key `DecryptOnly`.
  It is never deleted while the ledger holds wraps to it.
- **Recovery from phrase.** Re-derive the signing key at `/0`, the encryption key at `/110` for
  versions 1..n (n from the published records, or probed until a key matches the record), and the
  legacy keys.
  - Old payloads are readable because v1 wraps used the signing key, which is re-derived too.
  - The acceptance test restores a wallet and reads payloads wrapped both before and after the change.
- **Never logged.** Seeds, private keys and shared secrets are never logged. Buffers are zeroed after
  use, as the existing code does.
- **Gap to fix.** `DecryptWithKemAsync` does not zero the decapsulated secret (research F10 note).

## 4. Ledger contract changes (consensus-affecting)

1. **Signer identity persisted (F1, D3).** `TransactionModel` gains `Signatures[]`, each
   `{ algorithm, publicKey, signature }`, omit-when-null.
   - Legacy documents keep `Signature` and are re-verified as today. A `ws1` address carries the
     network byte and the raw public key, so the **algorithm comes from the address's network byte**.
     Signature length is never used, because P-256 and Ed25519 signatures are both 64 bytes.
   - `DocketHeader` gains `proposerSignature { algorithm, publicKey, signature }`, omit-when-null.
   - Neither field is inside `TxId` or the Merkle leaf (`DocketHasher.ComputeTransactionHash(txId,
     payloadHash, timestamp)`), so no existing hash moves.
   - **As built (PR 10a).** The entry type is `LedgerSignature` (`Sorcha.Register.Models`), shared by
     both fields. `publicKey` and `signature` are base64url, like the legacy `Signature`; MongoDB stores
     them as BSON Binary. `Signatures[]` is written from what the validator verified on submission (the
     producer's `SignatureInfo`, which already carried the wallet-reported algorithm and key since
     PR 2), with the algorithm normalised to its canonical registry name; an unresolvable label is
     recorded as given, never replaced by a guess. Golden vectors captured on master before the change
     pin the Merkle leaf, root, docket hash, and the JSON (canonical, Sorcha, default, web) and BSON of
     a legacy transaction and docket.
   - **Code differed from this section:** the docket header is reached by more hops than listed —
     `DocketModel`, the client's private `WriteDocketRequest` and `DocketResponse`, the server's
     `WriteDocketRequest`, and the Peer's relay copy and replica rebuild. Stored transactions are read
     from MongoDB straight into `TransactionModel`, so `LedgerSignature` needs its own class map (the
     key and signature are stored as Binary).
   - **The Peer proposer check is carried, not enforced (PR 10a).** The Peer Service already had a
     proposer-signature check (`DocketFinalizationService`) that always skipped, because no docket
     carried one. Enforcing it now would refuse every replicated genesis docket: `GenesisManager` signs
     docket 0 with the system wallet's **primary** key (`SignDataAsync`, no derivation path) while the
     roster holds the docket-signing key [read]. So the ledger shape is carried to the replica and its
     verification is deferred to PR 11, together with the genesis signer. **Enforced in PR 11b** (see item 5).
   - **Re-verification and agreement (PR 10d).** `StoredSignatureVerifier` (`Sorcha.Validator.Core`)
     re-verifies a stored transaction or docket from its own data, both shapes: `Signatures[]` by its
     algorithm with entry 0 anchored to a `ws1`/`ws2` sender; a legacy `ws1` document by the address's
     network byte and key; a legacy `ws2` or P-256 `ws1` document is *unverifiable*. At the Register
     docket write a **local** (validator) write is refused only by the rules the Validator applied on
     submission (agreement, verification, `VAL_SIG_004`) — a 422 there follows the lease confirmation
     and would lose the batch — and the proposer signature is recorded, not enforced. A **replicated**
     write is verified as history (`historical`: an algorithm disabled since still verifies) and
     **never refused**, because refusing history stalls replication; the verdict is logged and counted.
     The direct submit refuses (400). Stacked on PR 10b so the gate and the Validator share the anchor.
   - **Verified ≠ provenance.** Signer identity is outside every hash, so a hostile relay can strip it
     (the document then reads as legacy, undetectably) or replace it with its own valid signature over
     the same digest. "Re-verifiable from the register" means signature-valid, not provenance-proven,
     until signer identity is committed. PR 11b made the Peer's proposer check roster-checked (item 5), which
     narrows *replacement* to another roster validator's signature; committing signer identity inside a
     hash was not done in PR 11 and remains open.
   - **Deploy order for this field is Peers first.** A master-era Peer finds `proposerSignature`,
     demands `signatureValue`, and refuses the docket. This refines §4.8 ("validators and register
     first"): for PR 10 the order is Peers, then Register, then validators.
2. **The sign API returns the algorithm (F4).** `SignTransactionResponse.Algorithm` uses the canonical
   name and is required. The client throws if it is absent. There is no `?? "ED25519"`.
3. **gRPC.** `WalletAlgorithm` in both protos gains PQC values, **appended** with new tag numbers.
   `Unspecified` → error.
   - **As built (PR 10c).** Items 2 and 3: `SignTransactionResponse.Algorithm` is a `required` member
     whose initialiser refuses null/empty (`required` alone lets `"algorithm": null` through), so every
     client that reads the contract type fails on a response without a usable algorithm; the last sign-path
     guess (`CreateRegisterWizard` labelled attestations with the wallet's algorithm `?? "ED25519"`)
     now uses the response. The proto gains `ML_DSA_65 = 4`, `SLH_DSA_128S = 5`, `SLH_DSA_192S = 6`
     (signing algorithms only; ML-KEM-768 is never a wallet's signing algorithm). The Wallet maps
     through the registry and refuses an algorithm it cannot carry (it used to send `Unspecified`).
     **Code differed:** the Validator's local-signing client (`WalletIntegrationService`) casts its
     own `WalletAlgorithm` enum straight to a `WalletNetworks` byte, and the values do not line up
     (`ED25519 = 1` there; in `WalletNetworks`, `1` is `NISTP256` and Ed25519 is `0x00`) [read]. Its PQC values are
     refused explicitly rather than extending that cast; fixing the cast belongs with local consensus
     verification (PR 11).
4. **Roster.** `ValidatorRosterEntry.Algorithm` is required on read. The validator rejects a signature
   whose claimed algorithm disagrees with the roster entry's (research K-5).
   - **As built (PR 11a).** `[JsonRequired]` on the property (the converter already refused numeric, null
     and unknown values; absence read as Ed25519, the enum's zero). Serialisation is unchanged, so no
     canonical bytes move. A control record whose roster omits an algorithm reads as *no* control record
     through the two-shape `RegisterControlPayloadReader`, so consumers see "no roster" and refuse. The
     agreement check lives in `ConsensusSignatureVerifier`.
   - **"Research K-5" does not exist**: `research.md` has no K-series entry. Implemented from this
     paragraph alone; the reference is dangling.
5. **Receipts and votes.** Votes sign with slot 102 (docket-signing), not the primary key, so they are
   roster-verifiable (D4).
   - **As built (PR 11b).** Votes sign `VoteSigningHelper.VoteDigest` —
     `SHA-256("sorcha:consensus-vote:v1" ␟ registerId ␟ docketHash ␟ approve|reject ␟ validatorId)` —
     pre-hashed with slot 102. **Code differed / design gap:** the design moved the key only; on the
     proposer's key a vote over the bare docket hash would be byte-identical to a proposer signature
     (a relay could present a vote as `ProposerSignature`), and approve/reject signed the same bytes. The
     domain tag closes both. `GenesisManager` signs docket 0 with slot 102 (it used the primary key).
     `WalletIntegrationService` signs via gRPC `SignData` with the docket-signing context instead of
     exporting a private key over `GetDerivedKey` (derived from the primary key at non-purpose paths — the
     "known gap" left by PR 7); `GetDerivedKey` now refuses (`UNIMPLEMENTED`).
   - **The Peer gate is split out of PR 11b into PR 11d (T038b).** PR 11b leaves the Peer's
     `DocketFinalizationService` exactly as master has it — the PR 10a deferral: the ledger-shaped proposer
     signature is carried to the replica, not enforced. Two rewrites of the gate inside PR 11b each came back
     from review with new criticals (a second payload installing a roster, content outside the Merkle leaf
     rewritable, an error read as an empty history and memoised), and the gate is its own concern. See
     PR 11d.
   - **Deploy prerequisite (R1).** From PR 11b, docket 0 is signed with `sorcha:docket-signing`. Dockets 0
     built by PR 10a–11a validators are primary-key signed; the PR 11d Peer will refuse them. SEC-016 ends
     in a re-genesis of n1 and tiny, so there is no pre-PR 10 ledger to stay compatible with — re-genesis
     before deploying the PR 11d Peer.
6. **Consensus verification.** It moves off wallet `/verify` to local `ICryptoModule.VerifyAsync` via the
   registry (F8), with the pre-hash fixed. This is a separate prerequisite PR with its own multi-validator
   test.
   - **As built (PR 11a).** F8 confirmed by reading and by test: `/verify` hashed `UTF8(hex)`, decoded
     base64 where consensus sent base64url, and mapped classical algorithms only, so no consensus
     signature could verify. `ConsensusSignatureVerifier` (`Sorcha.Validator.Core`) verifies the raw 32
     bytes of the docket hash, resolves the algorithm fail-closed, and requires the key to be an Active
     `sorcha:docket-signing` roster entry (matched by key) under the recorded algorithm. Every signing
     algorithm in the registry verifies (tested). `DocketSigningRoster` picks the roster: the sealed one
     for docket ≥ 1, the docket's own control roster for docket 0 (trust on first use) — refused outright when
     a roster is already sealed (a second genesis would let its proposer choose who judges it).
   - **Review fixes (PR 11a):** no dedupe / penalty on the claimed validator id (P7); proposer-key votes not
     counted (R3); the tally counts the proposer's own verified signature and divides by the roster's active
     docket signers, not the peer registry (R2) — so N=2 seals, and a one-signer roster whose peer query
     returns the proposer seals on its own signature. A second genesis is refused.
   - **Code differed:** (a) the vote key was compared to the validator **registry's** `PublicKey`, which
     auto-registration fills with the system wallet *address* — never a key; replaced by the roster check,
     one vote per roster key. (b) `ValidateAndVoteAsync` never recomputed the docket hash or Merkle root,
     and on an engine exception approved on a structural check alone (fail open, node-dependent); both
     fixed. (c) `DocketConfirmer` passed `UTF8(hex)` (64 bytes) to verify and sign methods that require 32
     and throw — it could not confirm anything (it is reached only by `ReceiveConfirmedDocket`, which no
     client calls). (d) `WalletIntegrationService` cast its enum to a `WalletNetworks` byte; now resolved
     by name.
7. **Sizes.**
   - Set gRPC `MaxReceiveMessageSize` and `MaxSendMessageSize` explicitly (16 MB) on validator and
     register servers and on every validator↔validator client channel.
   - Add a byte cap on docket assembly, `MaxDocketBytes` (default 4 MB), alongside the count.
   - Align the two `MaxTransactionsPerDocket` defaults (100 vs 1,000).
   - Correct `GetWrappedKeyOverhead` (1,160 / 124).
   - Check SignalR, QR, JWT and Mongo against measured sizes in Phase 5.
8. **Version skew.** The rule is the one F194 set: **deploy validators and register first, producers
   second.**
   - New validators accept both shapes.
   - An old validator would drop `Signatures[]`. Harmless for Ed25519 (verified via `ws1`). For an
     ML-DSA transaction it is ignorable on an old node but unverifiable from its register.
   - Hence no producer emits ML-DSA by default until every validator on the network runs the new code.
     A network-wide `MinValidatorVersion` gate is checked at producer startup against the roster's
     advertised versions [design; confirm the mechanism exists].
9. **Submission rules (as built, PR 10b; consensus-affecting).** The signature rule resolves the
   algorithm through the registry, fail-closed (underscore spellings now verify; `VAL_BP_002` and the
   routing attestation resolve the same way, and `VAL_BP_002` refuses an unresolvable label instead of
   skipping). **Code differed from §4.1's "the key must match the sender address":** several producers
   sign with a derived purpose key and claim no address (register control, blueprint publish,
   governance, crypto policy), so their `SenderWallet` becomes base64url of the derived key, and
   genesis ingestion signs as `"genesis-ceremony"`. A blanket rule would refuse all of them. The anchor
   (`VAL_SIG_004`) therefore binds the **claim**: when `SignedBy` is a `ws1`/`ws2` address, the key must
   encode or hash to it. That is the value the engine trusts downstream (replay key, revocation
   authority, `SenderWallet`). Recognised by prefix, because a P-256 `ws1` address is too long for
   Bech32 decoding.
   **Still open [read, not executed]:** a `SignedBy` that is *not* an address is still unanchored, and
   revocation authority (`VAL_REV_005`) compares `SignedBy` to the target's stored `SenderWallet` by
   string equality. A purpose-key producer's `SenderWallet` is base64url of its key and genesis
   ingestion's is `"genesis-ceremony"`, so a revocation signed by any key with `SignedBy` set to one of
   those strings would pass the original-signer test for such a target. The fix is for revocation
   authority to compare the identity derived from the signing key, not the claim. It is also skipped entirely
   when `SignedBy` is null or empty.
   **Review fixes (PR 10b):** replay protection is skipped when the signature step failed, so a forged
   claim cannot consume the named wallet's sequence number; a `SignedBy` with whitespace or
   non-printable-ASCII characters is refused. Confirming validators do not receive `SignedBy` over
   gRPC, so on them `VAL_SIG_004`, replay and `VAL_REV_005` see no claim — PR 10e.

11. **The Peer replication gate (as built, PR 11d; split out of PR 11b).** The Register never refuses a
   replicated write, so the Peer's `DocketFinalizationService` is the only gate. It fails closed (header,
   chain from the local Register, docket hash, content bound to the Merkle root, proposer against the
   roster as of N−1) — see the Peer README for the steps. Second-review findings and their fixes:
   - **F1 / F7:** rosters are read with ONE shared implementation, `ValidatorRosterResolution`
     (`Sorcha.Register.Models`), used by `GovernanceRosterService`, `DocketSigningRoster` and the Peer:
     `Payloads[0]` only (a leaf commits to nothing else), the Validator's genesis rule at docket 0 and its
     last-populated-roster rule after. A transaction with other than exactly one payload is refused; so is a
     docket carrying two rosters (the Validator orders such ties by store order, not ledger order).
     `SystemRegisterSyncVerifier` verifies the transaction the roster is read from, not the first
     `Control`-labelled one.
   - **F2 (roster half):** [read] a relay CAN swap `Signatures[]` undetectably — the signed bytes are
     `"{TxId}:{PayloadHash}"`, both in the leaf, and the key is outside every hash — so a per-transaction
     signature check binds nothing about who signed. Instead: every `Payloads[0]` is re-hashed (confirmed
     [read]: `ValidatePayloadHash` is unconditional and fatal, and the projection stores
     `Data = base64url(raw JSON)`, `Hash = PayloadHash`, so the hash is over the stored bytes for every
     validator-sealed transaction, encrypted envelopes included); roster-bearing is derived from that
     content, not the label; and the Validator refuses, at validation, a roster-bearing payload not typed
     Control (`VAL_STRUCT_012`), so content and label agree on honest data. **Unverified:** transactions
     written by other paths (the direct `POST .../transactions`, revocation records with `base64`
     encoding) may not follow the hash rule; a docket carrying one would be refused by replicas.
   - **F3:** the roster is not read from the governance-history endpoint (its client returns an empty page
     on error) but from the content of the local Register's dockets; a failed read refuses and is never
     memoised. This also removes F6 (the history page cap).
   - **F4:** a conflicting docket at a held height is evicted and reported as the held height (it used to
     fail every sync pass); sync responses are cut to dockets after the requested height.
   - **F9:** the test double now behaves like the real client (false on a 409; null or an empty page on
     error), so F3 and F4 went red honestly.
   - **Found, not fixed:** F5 (replicas accept a single roster signature, no quorum, persist no votes);
     F6 is moot (no history endpoint); F8 (docket 0 of a non-system register is trust on first use).
   - **Item 7 — the other half of F2 — is Stuart's decision.** Everything outside the leaf is rewritable on
     a replica: `Signatures[]`, `Signature`, `SenderWallet`, `MetaData` (type, blueprint, action),
     recipients, tracking data, and the docket's `proposerSignature`. Options, all consensus-affecting and
     all needing the Register, Peer, Validator and provenance verifiers to change together, golden vectors
     regenerated and a re-genesis:
     (a) **extend the leaf** to hash a canonical transaction envelope (signer keys and algorithms, type,
     blueprint, action, sender) alongside `(TxId, PayloadHash, TimeStamp)` — inclusion proofs change format;
     (b) **add an envelope root to the docket header**, included in the docket hash the proposer signs —
     the leaf and inclusion proofs are unchanged, and stripping or swapping any envelope field breaks the
     docket hash; cheapest to verify;
     (c) **sign the envelope** — every producer's signing contract changes (`"{TxId}:{PayloadHash}"` gains
     the signer and type); the widest blast radius. (b) is the least invasive; none is implemented.

## 5. Interaction with SEC-018

- SEC-018 enforces the register's `CryptoPolicy` (accepted, required, deprecated, Strict) in validation,
  deterministically by ledger order.
- SEC-016 changes **`CreateDefault()` for new registers only**: accept `ML-DSA-65`, `SLH-DSA-128s`,
  `SLH-DSA-192s`, `ML-KEM-768`; deprecate `ED25519` and `NISTP256`; no RSA.
  - Mode is **Permissive until SEC-018 ships**, then Strict (requires `ML-DSA-65` for new signatures,
    `ML-KEM-768` for new wraps).
  - Existing registers keep their policy until governance changes it.
- **Lock-out (SEC-018 req 7).** A register whose genesis policy accepts only Ed25519 would refuse
  ML-DSA validators' signatures once SEC-018 is Strict. Mitigations:
  - (a) a policy update must precede validator key rotation (enforced by the rotation endpoint);
  - (b) Genesis and Control exemptions still come only from `IExemptionAuthorityResolver`;
  - (c) `LegacyVerifyOnly` algorithms always **verify** on replay regardless of current policy, because
    history is judged by the policy in force at its ledger position.
- **Validators at different versions:** see §4.8. Policy changes take effect by ledger position, never by
  wall clock (#1775).
- **Wrap policy.** SEC-018 extends enforcement to `wrappedKeys[].algorithm` against
  `AcceptedEncryptionSchemes` (research F11). Today nothing reads it.

## 6. Existing wallets, organisations, registers and n1

- **This repo is pre-release.** n1 and tiny can be wiped. A clean re-genesis is **simpler than a
  migration**:
  - a new offline ceremony with ML-DSA-65, which needs Stuart's machine (genesis custody);
  - a new compiled-in genesis anchor;
  - every prior register, org and wallet on n1 and tiny is gone (as for every previous anchor change).
- **No other installation is assumed resettable.** For one that is not reset:
  - Ed25519 wallets keep signing **only** where their register's policy still accepts Ed25519. They keep
    verifying and decrypting forever.
  - They have no encryption key. On the next sign-in with the phrase ("upgrade wallet"), the service
    derives and publishes the slot-110 key. Until then they cannot *receive* on PQC-only registers, and
    the refusal says so.
  - A random, non-phrase KEM key is **not** offered, because recovery would lose data (D5).
  - Existing registers keep their genesis policy. Moving them is a governed policy change.
  - Existing orgs keep their Ed25519 `OrgMasterKey` rows as verify-only. A new master key at ML-DSA-65
    is provisioned on the next rotation.
- **Re-wrapping cannot protect ciphertext already copied.** Data wrapped to X25519 on any register is
  exposed to anyone who copied the ledger, forever. This goes in `docs/security-model.md` in so many words.

## 7. HAIP and OpenID4VC with a PQC-primary org or holder (D6)

Today OID4VCI signs with the **Ed25519** VC-issuance key while HAIP metadata advertises ES256, and the
ES256 co-key signs only X.509 certificates (#1699, `CERT_KEY_MISMATCH`).
- **Option A:** the org's OID4VCI issuance key **is** the slot-106 ES256 co-key. It is the same key the
  X.509 cert certifies and the one published as `#vc-issuance-n` (EC JWK) in the org DID document.
  - Risk, unread: `IssuanceKeyService` rotation (`#vc-issuance-{n}`, a key per rotation) and the #1759
    status-list signer pinned at list creation may both assume a rotatable issuance key, and a single
    fixed slot-106 key may break them.
- **Option B:** keep the existing rotatable issuance key, but derive it as **P-256** instead of Ed25519.
  The org cert then certifies that key, not the slot-106 co-key.
- Both fix #1699. The choice needs `IssuanceKeyService` and the #1759 signer read first (Phase 3 plan).
- The org's ML-DSA key signs ledger and governance data only.
- Holders already present with ES256 (PWA device key; the slot 105/108 co-key for server wallets).
- The acceptance test issues and presents end to end with an ML-DSA-65 org and holder.

## 8. PR plan (one concern each, all `[SEC-016]`)

| # | PR | Phase | Consensus? |
|---|---|---|---|
| 1 | Algorithm registry, **addition only**: descriptors, aliases (including legacy underscore spellings), purpose, status, sizes, fail-closed `Resolve`. Characterisation tests pin what every existing list accepts today. No caller changes. | 1 | no |
| 1b | Route the validator lists (`ValidationEngine`, `TransactionValidator`, `CryptoPolicy.KnownAlgorithms`, `SignatureAlgorithmConverter`) through the registry. Each acceptance delta is listed in the PR (SLH-DSA-192s, `NISTP256`, `ES256` / `P-256` aliases). | 1 | **yes** |
| 2 | Default-algorithm settings (`Cryptography:DefaultSigningAlgorithm` / `DefaultEncryptionAlgorithm`) with startup validation. **Values stay ED25519 / today's behaviour in Phase 1; they flip in PR 12.** The wallet sign response returns `Algorithm` (additive). Clients then drop `?? "ED25519"` and fail when it is absent. | 1 | no |
| 3 | Remove BLS: endpoints, provider, MCL package, CLI command and Refit methods, UI panel, gateway route, docs. A 404 test; each deleted test named. | 1 | no |
| 3b | Remove dead `KeyManager` and `Transaction.SignAsync`, and `RangeProofProvider` (D11). Disable the ZK inclusion endpoints by default (D11) and open an issue. | 1 | no |
| 4 | CI gate `check-classical-defaults.ps1` + `.classical-crypto-boundary-allowlist`: a ratchet seeded from Appendix A, with a test that plants a violation (`-SelfTest`). Two lists: `.classical-defaults-allowlist` (ratchet, may only shrink; each SEC-016 PR that removes a default lowers its line) and `.classical-crypto-boundary-allowlist` (permanent policy, B1-B11). Scans `src/**/*.cs` and `*.razor` only; PowerShell, demos and JSON are out of scope. | 1 | no |
| 5 | #1581 empty-batch fail-closed: failing test first, against the real service | 1 | no |
| 6 | NIST ACVP vectors for ML-DSA-65 and ML-KEM-768. Files fetched from NIST with the commit pinned and provenance recorded. Report which groups the wrappers can express and which are skipped (keygen runs HKDF before `FromSeed`; there is no context parameter). | 1 | no |
| 7 | Derive-at-creation purpose and encryption keys (`WalletDerivedKey`, D5 = A), fixing F2/F3, with a restore test | 2 | no (custody) |
| 8 | Encryption key (slot 110), storage, participant-record v2, resolver, holder-keys | 2 | yes (schema) |
| 9 | Wrap v2, decrypt dispatch on recorded algorithm, `LegacyEnvelopeDecryptor`, refusal policy | 2 | yes |
| 10 | Persist signer identity (`Signatures[]`, `proposerSignature`); sign API returns algorithm; proto values | 3 | yes |
| 11 | Consensus verification off wallet `/verify`; votes on slot 102 | 3 | yes |
| 12 | ML-DSA-65 default for system, validator, org and genesis wallets; CLI ceremony; registry statuses | 3 | yes |
| 13 | HAIP issuance key aligned with ES256 (D6: decided after reading `IssuanceKeyService` rotation and the #1759 signer); DID documents (D8) | 3 | no |
| 14 | UI create-wallet screen; `CreateDefault()` for new registers | 3 | no |
| 16 | **ML-DSA-87 and ML-KEM-1024** as selectable options (D16): appended `WalletNetworks` values, registry entries, ws2 address set, policy names, ACVP vectors, the UI's advanced group | 4 | yes |
| 15 | Docs, size and timing figures, cold start, walkthroughs. **Ask before touching n1 or tiny.** | 5 | no |

## 9. Decisions

Recorded in `spec.md` → "Decision outcomes" (2026-12-31).

## 10. Open items (recorded from the PR 8 review, 2027-01-01)

- **Binding signature scheme (settled in PR 8).** The key-binding statement is signed under a
  signing context, `"sorcha:encryption-key-binding:v1"`: Ed25519ctx for Ed25519, and the FIPS 204 / 205
  context for ML-DSA-65 and SLH-DSA-128s / -192s. A tag in the preimage alone is not enough:
  `POST /api/v1/wallets/{address}/sign` signs arbitrary bytes, prehashed or not, with a wallet's primary
  key for service tokens, so an ordinary signature over the digest was forgeable through it (review
  finding A). **NIST P-256 cannot bind.** ECDSA has no context mode, and prehashed primary-key signing
  is used by services today (invitations, consensus votes, genesis), so a P-256 wallet holds no envelope
  key. Revisit if prehashed primary-key signing is closed for P-256, or when ML-DSA-87 is added
  (PR 16 must add its context mode to `ContextSignatures`).
- **Binding replay / key-version rollback.** Nothing requires a published `keyVersion` to be ≥ the
  previously published one, so an older, still-valid binding could be republished. To be settled with
  rotation (§3.5).
- **Restore derives key version 1 only.** Restore and reactivation derive only `keyVersion` 1; §3.5 says
  versions 1..n. To be settled with rotation.
- **`ExternalRecipientKeys` are not binding-checked**, by design: they are supplied by the sender, who
  already holds the plaintext. (PR 9 review: they are used only for recipients with no resolvable
  entry, and must equal any verified key for the same wallet.)
- **Known classical wraps outside the sender policy.** `RecoveryKeyService.WrapRecoveryKeyAsync`
  (Wallet.Core) wraps a recovery key with `CryptoModule.EncryptAsync` to a caller-supplied classical key.
  It is wallet-internal, not register-governed, and has **no production caller** today (org recovery does
  not call it). Plan: when org recovery is built, wrap to the recipient's bound ML-KEM-768 key (wrap v2
  with its own context) or delete the method; until then it stays under the classical-defaults ratchet.
  `PayloadManager` (TransactionHandler) is the same shape and likewise has no register-facing caller.
