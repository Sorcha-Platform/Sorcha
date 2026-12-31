# Research: SEC-016 — post-quantum default cryptography

**Feature**: `198-pqc-default-crypto` · **Task**: SEC-016 (depends on, does not replace, SEC-018)
**Phase**: 0 (inventory and design). **Status**: awaiting Stuart's decisions — nothing in `src/` changed.
**Read at**: master `c7c69edd1`, 2026-12-31.

Throughout, **[ran]** = executed on this machine; **[read]** = read from source, not executed;
**[inferred]** = deduced from code, needs a run to confirm. Inventory was gathered by five read-only
agents and the load-bearing claims were re-read directly (listed in §8).

---

## 1. External sources — what was actually read

| Source | Read? | What it says (quoted where it matters) |
|---|---|---|
| NIST crypto-transitions overview (csrc.nist.gov/projects/crypto-transitions), updated 30 Dec 2026 | **Read** | "Now: elliptic-curve cryptography on curves smaller than 384 bits, including P-256 and Ed25519, is deprecated. NIST recommends migrating off these curves now." · "After December 31, 2027: those elliptic curves are disallowed. The only exception is legacy use: verifying signatures and recomputing keys for information that is already protected." · RSA and P-384+ deprecated after 31 Dec 2028 · quantum-vulnerable public-key algorithms "planned to be generally disallowed" after 31 Dec 2032. |
| NIST timelines (…/timelines), updated 30 Dec 2026 | **Read** | ML-DSA "All uses: Acceptable"; **ML-DSA-65 is NIST's default parameter set**. ML-KEM all uses Acceptable; **ML-KEM-768 is the default** (NIST IR 8547 §4.1.2). ECDH on P-256: deprecated, then disallowed for new key establishment, legacy-use for recomputing. Composite note: after disallowance a classical scheme may still be *one input* to a composite with ML-KEM. Legacy use = "disallowed for applying new protection… still allowed for… decrypting data, verifying signatures or recomputing keys, if that protection was applied while the algorithm was acceptable or deprecated." |
| **X25519 specifically** | — | **Not named in the NIST key-establishment table** (it lists ECDH/ECMQV on NIST/SEC curves only). Only the overview's "curves smaller than 384 bits" wording covers it. This spec therefore says "X25519 is a sub-384-bit curve covered by NIST's overview guidance", not "NIST deprecates X25519". |
| NSA/USG joint statement, 30 Dec 2026 | **Not read** — HTTP 403 to the fetcher; a second attempt was refused by the session's permission policy. | Everything this spec says about "accelerated timeline" and "pairing-based cryptography in the most vulnerable group" is **the brief's wording, unverified**. That includes the urgency attached to BLS removal. Stuart: paste the text if you want it checked. |
| UK NCSC PQC migration timelines (ncsc.gov.uk/guidance/pqc-migration-timelines) | **Read** | Milestones by 2028 / 2031 / 2035. Crypto agility defined; organisations to set criteria for ending support for traditional algorithms. Names ML-KEM, ML-DSA, SLH-DSA. Gives no parameter-set recommendation and no per-curve list. |
| NCSC statement, 30 Dec 2026 | **Read** | "This update does not change the calculus on PQC migration"; focus on highest-priority actions by 1 January 2031. It mentions **neither ML-KEM/ML-DSA nor crypto agility**. |
| NCSC advisory of 1 Dec 2026 cited by the brief | **Not read.** | The "unchanged, ML-KEM and ML-DSA not threatened, agility stressed" summary is the brief's, unverified. |
| RFC 9964 (JOSE/COSE identifiers for ML-DSA, per the brief) | **Not read.** | Must be read before Phase 3 wires ML-DSA into JOSE or DID documents. |
| CNSA 2.0 | Not re-read | Brief: requires ML-DSA-87 / ML-KEM-1024. This spec never claims CNSA 2.0 for -65/-768. |

No page read uses "broken" for these curves. Neither does this spec.

## 2. Repo documents read

`.specify/constitution.md`, CLAUDE.md, SEC-016 and SEC-018 rows in MASTER-TASKS, the SEC-018 brief,
`docs/security-model.md`, `specs/040-quantum-safe-crypto/spec.md` (stories), `research.md` and
`data-model.md` (headings and decisions), and the `docs/reference/cryptography-zkp-quantum-analysis.md`
headings. The 1,154-line analysis doc was **not** read in full.

**`sorcha-pqc-docs-correction.patch`** is outside the repo, at
`C:\Users\stuart\OneDrive\Documents\Claude\Projects\Project Sorcha\` (location supplied by Stuart).
- It is commit `3551927`, dated 28 Dec 2026: 27 files, documentation, static pages and code comments
  only.
- `git apply --check` against `c7c69edd1` passes [ran].
- It describes the **current** defaults (Ed25519 default, ED25519 dockets, HMAC tokens, policy not
  enforced, SLH-DSA implemented, no CNSA 2.0), and agrees with C1, C2, C5 and F11.
- **One claim is wrong.** It says a PQC-primary issuer wallet "derives a classical co-key" that "signs
  the wire-format JOSE/COSE envelope". The co-key service has no caller, and OID4VCI signs with the
  Ed25519 issuance key (C3).

Phase 5 uses its file list as the work list:
- `.specify/specs/features/transaction-handler/spec.md`, CHANGELOG, README, STANDARDS
- `docs/` (applicability, architecture, llms-full, the two marketing docs, openid4vc-haip-integration,
  the reference docs, security-model, the two strategic-context docs) and `llms.txt`
- spec 040 quickstart and spec
- `wwwroot` compare, developers, docs, index and solutions
- the `WalletNetworks.cs` comments, the HAIP README, and the `ValidationEngine.cs` comments

## 3. Where the code contradicts the brief or the docs

| # | Claim (source) | What the code does | Evidence |
|---|---|---|---|
| C1 | ML-DSA signs "action signatures, docket signatures, and inter-service authentication tokens" (`docs/security-model.md`) | Dockets and all system wallets are **Ed25519**. Service tokens are **HMAC-SHA256 (HS256)**. ML-DSA is used only if a user picks it for a wallet. | `WalletEndpoints.cs:1900-1909`; `TokenService.cs:65-66`; `JwtAuthenticationExtensions.cs` (`ValidAlgorithms = HmacSha256`) [read] |
| C2 | SLH-DSA "Not implemented" (`docs/security-model.md`) | SLH-DSA-SHA2-128s and -192s are implemented, and both sign and verify. | `PqcSignatureProvider.cs:135-205`; benchmark §6 [ran] |
| C3 | "HAIP derives a classical co-key… for every issuer identity" (`docs/security-model.md`) | `IHaipIssuerCoKeyService` is registered and **has no caller**. OID4VCI credentials are signed by the org VC-issuance key, which is **hardcoded Ed25519**. | `Wallet.Service/Program.cs:148`; grep [read]; `OrgKeyDerivationService.cs:59,193,372`; `IssuanceKeyService.cs:533-543` |
| C4 | Trap 4: "WalletNetworks.ED25519 is 0 … TryParseAlgorithm leaves that value behind" | Confirmed. But **every** `TryParseAlgorithm` caller checks the bool. The real silent-Ed25519 paths are elsewhere: `Enum.TryParse<SignatureAlgorithm>(…) ? alg : ED25519` (hyphenated "ML-DSA-65" fails to parse against `ML_DSA_65`), and the wallet sign response, which never carries an algorithm (client default `?? "ED25519"`). | `RegisterCreationOrchestrator.cs:376-388` [read]; `SignTransactionResponse.cs` [read]; `WalletServiceClient.cs:190` |
| C5 | The wallet create API defaults to Ed25519 (implied) | It has **no** default: `Algorithm` is `[Required]`, and empty throws. The ~40 "defaults" live in callers: UI, CLI, service clients, server hardcodes and walkthroughs. | `CreateWalletRequest.cs:29-31`; `WalletManager.cs:82-83` [read] |
| C6 | Trap 10: BLS "no consensus use found" | Confirmed, no consensus use. But BLS **has callers**: CLI `validator threshold`, a UI admin panel (which calls a non-existent route), and Refit methods. | `ValidatorCommands.cs:1458,1638`; `ValidatorThresholdPanel.razor`; `ValidatorAdminService.cs:213` [read] |
| C7 | Ethereum secp256k1 "never used for Sorcha trust" | ES256K **is accepted when verifying VC issuers and holders**: did:ethr, did:pkh and SIWE. That is a trust decision at the external boundary. | `SdJwtService.cs:1103-1123`; `VerifiablePresentationValidator.cs:745`; `StatusListTokenVerifier.cs:25` [read] |
| C8 | Spec 040 R4: the transaction carries the PQC witness public key | The register persists **only the first signature's bytes**: no algorithm, no public key, no second signature. | `DocketRegisterProjection.cs:72-90` [read] |
| C9 | Spec 040 R6: PQC keys on a separate coin type `m/44'/1'/…` | They use the **same** BIP44 path plus HKDF-SHA256 domain separation (`"Sorcha PQC key generation v1\|<alg>"`). | `PqcSeedDerivation.cs:36-47` [read] |
| C10 | Trap 1: "an ML-DSA wallet can't be a disclosure recipient until it has an ML-KEM key" | Confirmed, and worse. An ML-DSA wallet created the normal way **cannot sign at any derivation path at all**, so it cannot be a validator, governance org or attesting owner. See F2. | §5 F2 [ran + read] |
| C11 | `docs/security-model.md`: ML-KEM "used for… the per-recipient disclosure path" | ML-KEM is supported but used **only** if the recipient wallet *is* a standalone ML-KEM wallet. The default wrap is Ed25519 converted to X25519 (libsodium sealed box). | `CryptoModule.cs:525-562`; `EncryptionPipelineService.cs:222-226` [read] |

## 4. Inventory — every asymmetric key use in `src/`

**Decision** column: **R** = replace with PQC for new keys and data, keep the classical form verify/decrypt-only;
**B** = keep at a named external boundary (§7); **X** = remove or disable; **K** = keep, out of scope (symmetric).
**Conf.** = protects long-lived confidentiality (harvest-now-decrypt-later exposure).

### 4.1 Ledger and consensus signatures

| # | Use | Algorithm today | Key / custody | Conf. | Decision | Evidence |
|---|---|---|---|---|---|---|
| L1 | User / participant action signatures | Wallet's algorithm, chosen by the caller (UI defaults to Ed25519) | Wallet Service, encrypted leaf key | No | **R** → ML-DSA-65 | `CreateWallet.razor:208`; `ValidationEngine.cs:908-985` |
| L2 | Docket proposer signature | Ed25519 (system wallet), slot 102, pre-hashed | Wallet Service system wallet `validator:{id}` | No | **R** | `DocketBuilder.cs:178-215`; `WalletEndpoints.cs:1900-1909` |
| L3 | Consensus votes | Ed25519, system wallet **primary** key (not slot 102) | same | No | **R** | `ConsensusEngine.cs:556-576` |
| L4 | Transaction receipts | Ed25519, slot 102 | same | No | **R** | `ReceiptGenerator.cs:96-125` |
| L5 | System-register genesis tx | Ed25519, offline ceremony key (CLI `--algorithm` default ED25519) | Stuart's machine (genesis custody) | No | **R** (new ceremony) | `system-register-genesis.json:11,20,28`; `SystemRegisterCommands.cs:80-93` |
| L6 | Register genesis / control (slot 101), blueprint-publish (slot 103) | Ed25519 system wallet | Wallet Service | No | **R** | `RegisterCreationOrchestrator.cs:330-471` |
| L7 | Org governance attestations and control txs (slot 100) | Org wallet algorithm (Ed25519 in practice) | Wallet Service (custody gap #1380) | No | **R** | `GovernanceSigningService.cs:215-228` |
| L8 | Detached governance approvals and delegations | Caller-supplied; model default ED25519 | Approver | No | **R** | `GovernanceApprovalSubmission.cs:61,64`; `DetachedApprovalVerifier.cs:130-229` |
| L9 | Participant-record publication | Signer wallet | Wallet Service | No | **R** | `ParticipantPublishingService.cs:326-350` |
| L10 | Routing-decision attestation (`VAL_ROUTING_002`) | Sender's wallet algorithm | Wallet Service | No | **R** (follows L1) | `ValidationEngine.cs:1295` |
| L11 | Hybrid signatures (`HybridSignAsync/VerifyAsync`) | Ed25519 + ML-DSA | — | No | **X** (no callers; witness key unbound to address — see F9) | `CryptoModule.cs:982-1090` |
| L12 | BLS threshold (`/api/v1/validators/threshold/*`) | BLS12-381 (pairing), native MCL | in-memory static | No | **X** | `Validator.Service/Program.cs:319-323`; `ThresholdEndpoints.cs` |
| L13 | ZK inclusion proofs (`POST …/proofs/inclusion`, `/verify-inclusion`) | Pedersen + Schnorr on secp256k1, **hand-built** | n/a | No | **X** (needs decision D11) | `ZKInclusionProofProvider.cs:27`; `Register.Service/Program.cs:3625,3683` |
| L14 | Range proofs | Bulletproof-style, secp256k1, hand-built | n/a | No | **X** (no caller in `src/`) | `RangeProofProvider.cs:28` |
| L15 | Peer node identity cert | Self-signed P-256, 10-year | Local PFX | No | **R** later, or **B** (D13) | `NodeIdentityProvider.cs:47-129` |

### 4.2 Encryption to a public key and key agreement

| # | Use | Algorithm today | Key | Conf. | Decision | Evidence |
|---|---|---|---|---|---|---|
| E1 | **Per-recipient payload-key wrap** (encrypted registers, sealed SorchaLocalWallet credentials, F085 file master keys) | Ed25519 converted to X25519 sealed box (default); P-256 ECIES; RSA-OAEP; ML-KEM-768 only for standalone KEM wallets | Recipient's **signing** key | **Yes — permanent and replicated** | **R** → ML-KEM-768 with a **separate key** | `EncryptionPipelineService.cs:222-226`; `CryptoModule.cs:346-373,525-562` |
| E2 | Unwrap of E1 | Dispatches on `wallet.Algorithm`. The recorded `wrappedKeys[].algorithm` is **ignored**. | Wallet's single key | Yes | **R** (dispatch on the recorded algorithm; old wraps decrypt-only) | `WalletManager.cs:978-1013`; `StateReconstructionService.cs:557-583` |
| E3 | F137 cross-node delivery key (`/api/v1/wallet/holder-keys`) | Wallet signing key; ED25519/NISTP256 only, otherwise throws | Wallet | Yes | **R** (return the KEM key) | `HolderKeyService.cs:134-173` |
| E4 | Register invitation envelope | Target org wallet's algorithm (Ed25519 converted to X25519 in practice) | Org signing key | Short-lived | **R** (lower priority) | `RegisterInvitationService.cs:155-158,262-266` |
| E5 | Recovery-key wrap (Feature 060) | AES-256-GCM master-key wrap; recovery key wrapped by ED25519/P-256/RSA map | — | Yes | **R or X** — [inferred] no production caller of the asymmetric part | `RecoveryKeyService.cs:37-131` |
| E6 | Persona vault | **Symmetric**: HKDF over the wallet private key bytes, then XChaCha20-Poly1305 | Wallet private key bytes | Yes (at rest) | **K**. Note: the content key changes if the primary key changes. | `PersonaCryptoService.cs:163-195` |
| E7 | mdoc proximity session | ECDH P-256 + HKDF + AES-GCM (ISO 18013-5 cipher suite 1) | Ephemeral; WebCrypto ECDH device key | Session-scoped (recordable) | **B** | `MdocSessionCrypto.cs:95-353` |
| E8 | TLS (Caddy, Kestrel), S2S mTLS (F191) | ECDHE key exchange; P-256 workload certs | Caddy ACME; PFX via env | **Yes**, if traffic is recorded | **B / separate task** (D13) | `docker/caddy/Caddyfile`; `WorkloadCertificateAuthority.cs:38-183` |
| E9 | Azure Key Vault DEK wrap | RSA-OAEP-256 (RSA-2048 default) | Azure KV | **Yes** (stored key material) | **D12** (decide: replace or boundary) | `AzureKeyProtectionProvider.cs:18-135`; `AzureKmsOptions.cs:28` |
| E10 | Legacy V1 `PayloadManager` | `CryptoModule.EncryptAsync` | caller | Yes | **X** if dead [inferred live via `TransactionBuilderService.cs:89,160,240` — confirm] | `PayloadManager.cs:75-370` |

### 4.3 External boundary (OpenID4VC/HAIP, mdoc, passkeys, devices, X.509)

| # | Use | Algorithm | Forcing standard | Decision | Evidence |
|---|---|---|---|---|---|
| X1 | OID4VCI credential signing (org VC-issuance key, slot 1) | **Ed25519 hardcoded** (EdDSA). HAIP metadata advertises **ES256 only**. | HAIP 1.0 requires ES256 | **B**: ES256, keyed per D6 | `OrgKeyDerivationService.cs:59-372`; `MetadataEndpoints.cs:57` |
| X2 | HAIP dev/config issuer key | ES256, config or ephemeral | HAIP | **B** | `Haip CredentialEndpoints.cs:296-310` |
| X3 | HAIP request-object signer (verifier cert, x5c) | ES256 | HAIP / EUDI | **B** | `RequestObjectSigner.cs:17,44` |
| X4 | Holder proof JWT / KB-JWT acceptance | ES256, EdDSA | OID4VCI, SD-JWT VC | **B** (EdDSA: review, see §7) | `Haip CredentialEndpoints.cs:183-233` |
| X5 | Credential, status-list and request-object verification | EdDSA, ES256, ES256K, RS256 | External issuers | **B** (verify-only list, §7) | `SdJwtService.cs:1086-1133`; `VerifiablePresentationValidator.cs:742-748` |
| X6 | SD-JWT signing for native credentials | EdDSA, ES256, RS256. **No ML-DSA.** | none today | **D7** | `SdJwtService.cs:1047-1084` |
| X7 | mdoc issuer (COSE ES256) and device key (P-256) | ES256 / P-256 | ISO 18013-5 | **B** | `MdocIssuer.cs:16,97`; `CoseKey.cs` |
| X8 | Passkeys (Fido2NetLib 4.3.3 defaults) | ES256 / EdDSA / RS256 (library default, [inferred]) | WebAuthn | **B** | `PasskeyService.cs:96-102` |
| X9 | PWA device key and mdoc ECDH key | WebCrypto ECDSA/ECDH P-256, non-extractable | WebCrypto has no ML-DSA/ML-KEM | **B** | `webcrypto-bridge.js:46-145` |
| X10 | Holder key slot 108, holder binding slot 105, device delegation | Ed25519 or ES256 co-key | KB-JWT / external verifiers | **B** (ES256) | `HolderKeyService.cs:175-199`; `HolderBindingKeyService.cs:88-90` |
| X11 | Status lists (org-signed and slot 109) | EdDSA / ES256 JWT | IETF Token Status List (JOSE) | **B** (ES256) | `StatusListTokenSigner.cs:69-140`; `CitizenStatusListPublisher.cs:317-333` |
| X12 | Tenant root CA, org certs, CRLs (slot 107, slot 106 co-key) | ES256 / P-256 only | EUDI X.509 | **B** | `InternalCaTrustProvider.cs:17-135`; `X509CertificateBuilder.cs` |
| X13 | Trusted-list (LOTL) import | RSA / ECDSA XMLDSig verify | ETSI TS 119 612 | **B** (verify-only) | `TrustedListImportService.cs:49-51` |
| X14 | Azure KV signing (KMS wallets) | ES256 / P-256 only | none (KMS capability) | **B** until KV supports ML-DSA; review | `AzureSigningProvider.cs:68-155` |
| X15 | DIDs: did:sorcha wallet/org documents, did:key | Ed25519 and P-256 only. PQC gets no key material (fails closed). | DID Core, multicodec | **R** (D8) | `SorchaDidResolver.cs:196-250`; `Multicodec.cs:118-125` |
| X16 | Ethereum / secp256k1 (SIWE, did:ethr, did:pkh, tx signing) | secp256k1 | Ethereum | **B** (isolated; ES256K verify-only at the VC boundary) | `Sorcha.Cryptography.Secp256k1/*` |
| X17 | OIDC social login ID tokens | Provider JWKS (RS256 typically) | OIDC | **B** (verify-only) | `OidcExchangeService.cs:360` |

### 4.4 Out of scope (symmetric or hash): keep

XChaCha20-Poly1305, AES-256-GCM, SHA-256, BLAKE2b, HKDF-SHA256, HMAC-SHA256 service and session tokens,
enrol-session and sync-cursor HS256, ASP.NET DataProtection, IndexedDB XChaCha content keys.

## 5. Findings that change the design

**F1. The register cannot re-verify a PQC transaction from its own data.** [read] `DocketRegisterProjection`
persists `firstSig.SignatureValue` and `SenderWallet`. It drops the algorithm, the public key and any
second signature. Classical `ws1` addresses embed the raw public key, so Ed25519 senders can be
re-derived. PQC `ws2` addresses are `SHA-256(network‖pubkey)`, so the key cannot be recovered from
them. `DocketHeader` stores no proposer signature at all. Result: under today's schema, "a reviewer
with a copy of the register can verify every step" holds for Ed25519 and **fails** for ML-DSA.

**F2. A normally created PQC wallet cannot sign with any derivation path.** [ran: derive step] [read: branch selection]
- Branch selection [read]: when Feature 060 recovery-key generation succeeds, new wallets get
  `RecoveryEnabled = true`, and `EncryptedMasterKeyBlob` then holds a blob the service cannot read
  (`WalletManager.cs:221-238`). Derivation-path signing therefore takes the "legacy-leaf" branch:
  `DeriveKeyAtPathAsync(leafPrivateKey, …)` → `ExtKey.CreateFromSeed(leaf)`
  (`WalletManager.cs:906-924`; `KeyManagementService.cs:120`).
- Derive step [ran]: the real `KeyManagementService.DeriveKeyAtPathAsync` (repo build, NBitcoin
  **10.0.26**) was given a real leaf from `CryptoModule.GenerateKeySetAsync`. Results:

  | Algorithm | Leaf size | Result |
  |---|---|---|
  | Ed25519 | 64 B | derives |
  | P-256 | 32 B | derives |
  | SLH-DSA-128s | 64 B | derives |
  | **ML-DSA-65** | 4,032 B | `ArgumentOutOfRangeException: A BIP32 seed should be between 16 and 64 bytes` |
  | **SLH-DSA-192s** | 96 B | same exception |

  NBitcoin 9.0.0 accepted an over-long seed, so the version matters.
- No test in `tests/` covers an ML-DSA wallet signing at a derivation path. Tests for #1689 and #1756
  cover primary-key and hybrid derivation only.
- Consequence: for these wallets every purpose key fails (docket-signing, register-control, attestation,
  blueprint-publish, the ES256 co-keys). Not yet run end to end through `POST /sign`.

**F3. Purpose keys of an original wallet and its recovered copy differ (pre-existing, classical too).** [read, inferred]
The original wallet derives purpose keys from `ExtKey(leaf)`. A wallet restored from its phrase takes the
direct-master branch, `ExtKey(BIP39 seed)`. These give different keys at the same path, so a recovered
org wallet's slot-100 governance key would not match the roster. **Needs an executing test.** It bears
directly on the "restored wallet gets back the same keys" criterion.
- **[ran, 2026-12-31, SEC-016 PR 7] Reproduced.** `PurposeKeyCustodyTests.F3_*` drives the real `WalletManager`,
  `KeyManagementService` and `CryptoModule`: create a wallet, restore it from its phrase in a separate
  repository, sign at `sorcha:docket-signing` on both. Before the fix the two public keys **differed** for
  Ed25519, P-256 and SLH-DSA-128s, and ML-DSA-65 / SLH-DSA-192s threw (F2). Trap found on the way: the
  in-memory repository's `CloneWallet` dropped `EncryptedMasterKeyBlob` (and four other fields), so a
  restored wallet read back took the leaf branch like an original and the test **passed vacuously** until
  the clone was fixed. Fixed by D5 = A; the same tests now pass for all five algorithms.

**F4. The sign API never reports the algorithm.** [read] `SignTransactionResponse` has no `Algorithm`, and
`WalletServiceClient.cs:190` substitutes `"ED25519"`. Every docket, vote, receipt, genesis and governance
signature is labelled ED25519 regardless of the key.

**F5. The algorithm name lists disagree.** [read] The table below covers the main sources. The wallet
`/verify` endpoint, `RecoveryKeyService`, `Multicodec` and `InitiateWalletLinkRequest`'s regex are
narrower still.

| Algorithm | `WalletNetworks` | `AlgorithmMapper` canonical | `CryptoPolicy.KnownAlgorithms` | `SignatureAlgorithm` enum | `ValidationEngine` set | `TransactionValidator` | proto `WalletAlgorithm` | participant schema v1 |
|---|---|---|---|---|---|---|---|---|
| Ed25519 | `ED25519=0x00` | ED25519 | ED25519 | `ED25519` (=0) | ✓ | ✓ | ✓ | ✓ |
| P-256 | `NISTP256` | NISTP256 | NISTP256 | `NISTP256` | ✓ (no ES256/P-256) | **NIST-P256 only** | ✓ | **"P-256"** |
| RSA-4096 | `RSA4096` | RSA4096 | RSA4096 | `RSA4096` | ✓ | **RSA-4096 only** | ✓ | "RSA-4096" |
| ML-DSA-65 | `ML_DSA_65=0x10` | ML-DSA-65 | ✓ | `ML_DSA_65` | ✓ | ✓ | **absent** | **absent** |
| SLH-DSA-128s | `0x11` | SLH-DSA-128s | ✓ | ✓ | ✓ | ✓ | absent | absent |
| SLH-DSA-192s | `0x13` | SLH-DSA-192s | **absent** | **absent** | **absent** | ✓ | absent | absent |
| ML-KEM-768 | `0x12` | ML-KEM-768 | ✓ (encryption) | n/a | n/a | n/a | absent | absent |

Ledger spellings already in the wild: `wrappedKeys[].algorithm` writes enum names with underscores
(`"ED25519"`, `"ML_KEM_768"`), and genesis writes `"ED25519"`. These must stay parseable forever.

**F6. Silent-downgrade and fail-open paths.** [read]
- `RegisterCreationOrchestrator.cs:376-388` labels the roster ED25519 when an `Enum.TryParse` fails.
  `SandboxRegisterProvider.cs:335-338` and `RegisterCreateTool.cs:489-493` do the same.
- `ActionExecutionService.cs:3114` silently skips an external recipient key whose algorithm string does
  not parse. It accepts only underscore enum names, so `"ML-KEM-768"` fails.
- `SignatureAlgorithm` and `WalletNetworks` both have Ed25519 = 0, so an absent JSON field deserialises
  as Ed25519.
- gRPC `ConvertAlgorithmToProto` maps any PQC wallet to `Unspecified`, and the Validator's
  `MapProtoAlgorithm` throws on that value.

**F7. #1581 is still open on one path.** [read; reported to Stuart 2026-12-31]
- `ResolvePublicKeysBatchAsync` returns an empty response on any non-2xx status or `HttpRequestException`.
- With every list empty, nothing is added to `unresolvedRecipients`. `recipients.Length == 0` then skips
  encryption, and step 10 takes the "Legacy plaintext path".
- Code: `ActionExecutionService.cs:1100,1152,1297`; `RegisterServiceClient.cs:1530-1545`.
- A failing test will be written in Phase 1. It is not fixed here.

**F8. Wallet `/verify` cannot verify PQC, and its hashing looks mismatched.** [read, inferred]
- The endpoint maps only classical algorithms.
- It hashes `UTF8(request.Data)`. `ConsensusEngine` passes the *hex* docket hash and the signer signed
  the raw 32 bytes, so multi-validator proposer and vote verification may never succeed for any
  algorithm. Needs a run.
- Code: `WalletEndpoints.cs:2030-2060`; `ConsensusEngine.cs:257-262,524-529`.

**F9. Hybrid verification trusts an unbound witness key.** [read]
- `HybridVerifyAsync` takes the PQC public key from the signature itself (`CryptoModule.cs:1068-1078`).
  Nothing binds it to the address.
- It has no caller in `src/`. The Validator would reject a hybrid JSON blob anyway, because it treats
  `SignatureValue` as a single signature.

**F10. The ML-KEM wrap uses the raw shared secret with no context.** [read]
- The 32-byte ML-KEM shared secret is used directly as the XChaCha20-Poly1305 key, with empty AAD and
  no version byte (`PqcEncapsulationProvider.cs:166-198`; `SymmetricCrypto.cs:257`).
- That is cryptographically sound (FIPS 203 output is a uniform key), but a wrapped key is not bound to
  its group or recipient.
- `GetWrappedKeyOverhead` estimates 1,120 bytes; measured is 1,160 (§6).

**F11. Register crypto policy does not govern wrapping.** [read] `AcceptedEncryptionSchemes` has no reader in
validation. Nothing in the Validator inspects `wrappedKeys[].algorithm`. SEC-018 findings 1–6 are all
**confirmed** (see `.specify/tasks/SEC-018…`). Finding 3 has a refinement: the engine already rejects
SLH-DSA-192s, but only because its set omits it.

**F12. Dead stubs.** [read] `KeyManager` and `Transaction.SignAsync` are not DI-registered and have no
non-test caller. Both hardcode Ed25519. Remove them in Phase 1.

**F13. Platform PQC APIs exist but are not used.** [ran] On this Windows host, .NET 10
`MLDsa.IsSupported` and `MLKem.IsSupported` are True and `SlhDsa.IsSupported` is False. The repo uses
BouncyCastle 2.7.0 throughout. Recommendation: stay on BouncyCastle. It is managed and so loads in
WASM. It derives from seeds deterministically. It covers SLH-DSA. Its behaviour is identical on Linux
containers, where platform support depends on OpenSSL 3.5.

**F14. Browser and mobile need no PQC.** [read]
- All wallet signing and decryption keys are server-custodied (Wallet Service).
- The PWA's local keys are WebCrypto P-256 device keys: boundary keys.
- The UI holds only AES-GCM token storage.
- The Capacitor app has no native crypto.
- So moving wrap and unwrap to ML-KEM needs no browser crypto.

## 6. Measurements [ran]

Harness: `measurements/pqc-bench.cs` (file-based app; re-run with
`dotnet run -c Release measurements/pqc-bench.cs`). Raw output: `measurements/baseline-2026-12-31.md`.

- **Host:** .NET **10.0.16**, Windows 11 Pro 10.0.26300, 32 logical CPUs.
- **Method:** median of 500 iterations after warm-up (10–20 for RSA and SLH-DSA). A different message is
  signed on each iteration, so ML-DSA's rejection-loop count varies as it would in use.
- **Paths:** "CryptoModule" is the repo path the services call; "BC direct" is BouncyCastle 2.7.0 with
  no wrapper.
- **Sizes:** measured from library output.

| Algorithm | Public key | Private key (stored) | Signature or wrap | Keygen µs | Sign or wrap µs | Verify or unwrap µs |
|---|---|---|---|---|---|---|
| Ed25519 (CryptoModule) | 32 | 64 | 64 | 66 | 70 | 134 |
| P-256 (CryptoModule) | 64 | 32 | 64 | 1,623 | 954 | 717 |
| RSA-4096 (CryptoModule, unseeded) | 526 | 2,348 | 512 | 447,229 | 7,551 | 111 |
| **ML-DSA-65 (CryptoModule)** | **1,952** | 4,032 | **3,309** | 642 | **937** | **233** |
| ML-DSA-65 (BC direct) | 1,952 | seed 32 | 3,309 | 192 | 565 | 179 |
| ML-DSA-44 (BC direct) | 1,312 | seed 32 | 2,420 | 103 | 332 | 126 |
| ML-DSA-87 (BC direct) | 2,592 | seed 32 | 4,627 | 290 | 704 | 299 |
| SLH-DSA-128s (CryptoModule) | 32 | 64 | 7,856 | 136,088 | **1,150,522** | 1,042 |
| SLH-DSA-192s (CryptoModule) | 48 | 96 | 16,224 | 192,448 | **1,972,189** | 1,759 |
| Ed25519→X25519 sealed-box wrap of 32-byte key | 32 | 64 | **80** | — | 260 | 203 |
| P-256 ECIES wrap | 64 | 32 | 124 | — | 2,519 | 2,330 |
| RSA-OAEP wrap | 526 | 2,348 | 512 | — | 142 | 7,459 |
| **ML-KEM-768 wrap (KEM + XChaCha)** | **1,184** | 2,400 | **1,160** | — | **303** | **384** |
| ML-KEM-768 KEM only (BC direct) | 1,184 | seed 64 | 1,088 | 118 | 283 | 379 |
| ML-KEM-1024 KEM only (BC direct) | 1,568 | seed 64 | 1,568 | 166 | 168 | 230 |
| ML-DSA-65 passed to `EncryptAsync` | — | — | **refused**: `InvalidParameter`, "a signature algorithm, not an encryption scheme" | | | |

Readings:
- Per signature, ML-DSA-65 costs about 13× Ed25519 to sign through CryptoModule (≈0.9 ms) and about
  1.7× to verify (≈0.23 ms).
- The gap between CryptoModule and BC direct is about 1.7× on signing and 3.3× on keygen. It is
  probably the per-call decoding of the 4,032-byte expanded key, so it is headroom (store the 32-byte
  seed instead).
- SLH-DSA signing takes **1.2–2.0 s**. That rules it out for validators, dockets and receipts.

**Ledger size, before and after.** These are **computed** from the measured sizes above, not from a
serialised ledger. Real figures come in Phase 5.
- Base64url lengths: Ed25519 signature 86 chars, ML-DSA-65 signature 4,412, ML-DSA-65 public key 2,603,
  Ed25519 wrap 107, ML-KEM-768 wrap 1,547.
- Addresses are about the same length: `ws1` + Ed25519 key versus `ws2` + 32-byte hash.

| Quantity | Ed25519 / X25519 today | ML-DSA-65 / ML-KEM-768 | ML-DSA-65 plus public key persisted (D3) |
|---|---|---|---|
| Signature material per persisted transaction | 86 chars | 4,412 | 7,015 |
| Per recipient in an encrypted group | 107 | 1,547 | — |
| A docket of 100 transactions, signature material | ~8.6 KB | ~441 KB | ~702 KB |
| A docket at `MaxTransactionsPerDocket` = 1,000 (genesis policy) | ~86 KB | ~4.4 MB | ~7.0 MB |
| Receipts (one per transaction) | +86 each | +4,412 each | — |

Two points:
- The validator's own `DocketBuild:MaxTransactionsPerDocket` is **100** (`appsettings.json:45`), while the
  genesis policy default is 1,000. At 1,000 transactions, a PQC docket in a `VoteRequest` passes the
  **ASP.NET gRPC default receive limit of 4 MB**. That limit is the framework default [inferred]: only
  the Peer service sets 16 MB (`Peer.Service/Program.cs:149`). The validator and register gRPC servers
  and every client channel use defaults.
- The 10 MB HTTP body cap and MongoDB's 16 MB document limit hold, provided docket size stays at 100
  transactions or is byte-capped.

## 7. External-boundary exception list (draft, CI-enforced allowlist in Phase 1)

| # | Boundary | Classical algorithm allowed | Forcing standard | Allowed use | Review by |
|---|---|---|---|---|---|
| B1 | OpenID4VCI / OpenID4VP / HAIP credential and request-object signing | ES256 (P-256) | HAIP 1.0 | New signing **only** with boundary keys (slot 106 co-key, verifier cert) | 2027-06-30 (HAIP PQC profile?) |
| B2 | Credential, KB-JWT and status-list **verification** from external issuers and holders | ES256, EdDSA, RS256, ES256K | SD-JWT VC, did:ethr / did:pkh | Verify only | 2027-06-30 |
| B3 | ISO 18013-5 mdoc: issuer COSE, device key, proximity ECDH | ES256 / P-256 | ISO/IEC 18013-5 cipher suite 1 | New signing and key agreement | 2027-12-31 |
| B4 | WebAuthn passkeys | Authenticator's choice (ES256 / EdDSA / RS256) | W3C WebAuthn | Verify only | 2027-12-31 |
| B5 | Browser device keys (WebCrypto) | ECDSA / ECDH P-256 | WebCrypto has no ML-DSA / ML-KEM | Device-local signing and agreement | 2027-06-30 |
| B6 | X.509 tenant CA, org certs, CRL, LOTL import | ES256 / P-256; RSA and ECDSA XMLDSig verify | EUDI ARF X.509 profile, ETSI TS 119 612 | New signing (CA); verify (LOTL) | 2027-06-30 |
| B7 | Ethereum (SIWE, tx signing) | secp256k1 | Ethereum | Never a Sorcha trust anchor | n/a (chain-dictated) |
| B8 | OIDC social login | Provider JWKS | OIDC | Verify only | 2027-12-31 |
| B9 | Azure Key Vault (if D12 keeps it) | RSA-OAEP-256, ES256 | KMS capability | Wrap DEKs; KMS-wallet signing | 2027-06-30 |
| B10 | TLS / mTLS transport (if D13 keeps it out of scope) | ECDHE, P-256 certs | IETF TLS | Transport | 2027-03-31 |
| B11 | **Legacy verify / decrypt** of data protected before cut-over | Ed25519, P-256, RSA, X25519 sealed box | NIST "legacy use" | Verify and decrypt only, never new | until 2032 |

Every entry follows NIST's carve-out for legacy use or a standard that forces the algorithm. A boundary
key is never a Sorcha trust anchor: register, roster and governance keys are all PQC.

## 8. Claims re-read directly (not delegated)

These were read by me, beyond the agents' reports:
- `ActionExecutionService` resolve and unresolved logic (F7).
- `WalletManager` sign-with-derivation branches and `KeyManagementService.DeriveKeyAtPathAsync` (F2).
- `DocketRegisterProjection.ToTransactionModel` (F1).
- `SignTransactionResponse` (F4).
- Wallet `/verify` hashing (F8).
- `ConsensusEngine` vote construction and verify calls (L3, F8).
- `WalletGrpcService` proto mapping (F6).
- The `RegisterCreationOrchestrator` roster fallback (F6).
- `ValidationEngine` and `TransactionValidator` algorithm sets (F5).
- `wrappedKeys[].algorithm` write shape.
- The `HaipIssuerCoKeyService` "no caller" grep (C3).

Not re-read, so still agent-reported: the HAIP issuance chain beyond C3, passkey library defaults,
Azure KV activation, and `PayloadManager` liveness.

## Appendix A — sites that choose an algorithm for a NEW key or label

Source: the inventory agents' grep (2026-12-31), [read]. Line numbers are indicative. This is the work
list for PR 2 (defaults from settings) and the seed for the PR 4 CI gate. Verification-only maps, JWK
builders and display colours are excluded.

| Area | Site | What it picks |
|---|---|---|
| Wallet.Service | `Endpoints/WalletEndpoints.cs:1900-1909` | System / validator wallet `"ED25519"` |
| Wallet.Service | `Models/SystemWalletRequest.cs:42` | `RecoverSystemWalletRequest.Algorithm = "ED25519"` |
| Wallet.Service | `Endpoints/OrgKeyEndpoints.cs:110` | Org master key `"ED25519"` (ignores request) |
| Wallet.Service | `Services/Implementation/OrgKeyDerivationService.cs:59,161,175,193,337,351,372` | Org master / user / rotated keys Ed25519 |
| Wallet.Service | `Services/Implementation/OrgStatusSigningWalletResolver.cs:49` | Status-list signer wallet `"ED25519"` |
| Wallet.Portable / Core | `IOrgKeyDerivationService.cs:23`; `OrgMasterKey.cs:42`; `WalletDbContext.cs:779` + `InitialCreate.cs:132` (DB default) | Ed25519 |
| Tenant.Service | `Endpoints/BootstrapEndpoints.cs:158` | Bootstrap org wallet `"ED25519"` |
| Tenant.Service | `Models/Organization.cs:112` | `SigningAlgorithm = "ED25519"` |
| Tenant.Service | `Endpoints/ParticipantEndpoints.cs:793` | `request.Algorithm ?? "ED25519"` |
| Tenant.Service | `Services/WalletVerificationService.cs:303` | Challenge algorithm `"ED25519"` |
| Tenant.Service | `Models/Dtos/InitiateWalletLinkRequest.cs:25` | Regex `ED25519\|P-256\|RSA-4096` (PQC unlinkable) |
| Register.Service | `RegisterCreationOrchestrator.cs:376-388` | Roster label fallback to `ED25519` |
| Register.Service | `Program.cs:2722`; `GovernanceEnactmentService.cs:373` | Placeholder attestation `SignatureAlgorithm.ED25519` |
| Register.Models | `CryptoPolicy.cs:90-102`; `Resources/system-register-genesis.json` | Default policy order; genesis Ed25519 |
| Register.Models | `GovernanceApprovalSubmission.cs:61,64` | `Algorithm` / `DelegationAlgorithm` default ED25519 |
| Blueprint.Service | `SandboxRegisterProvider.cs:88,335-338`; `RehearsalOrchestrationService.cs:41` | Sandbox / rehearsal wallets `"ED25519"`, plus a parse fallback |
| ServiceClients | `IWalletServiceClient.cs:56,415`; `WalletServiceClient.cs:87,190,740` | Default params; `signResponse.Algorithm ?? "ED25519"` |
| ServiceClients | `ParticipantServiceClient.cs:278` | `algorithm ?? "ED25519"` |
| CLI | `WalletCommands.cs:72,585,706,1303`; `OrganizationWalletCommands.cs:62`; `SystemRegisterCommands.cs:82,93,111,704`; `RegisterCommands.cs:644`; `GovernanceCommands.cs:314`; `Models/Wallet.cs:43`; `Services/IWalletServiceClient.cs:166`; `HelpCommand.cs`, `CompletionCommand.cs` | Option defaults, hardcoded labels, help text |
| MCP | `Tools/Participant/WalletSignTool.cs:199,299`; `Tools/Designer/RegisterCreateTool.cs:489-493`; descriptions in `WalletInfoTool.cs:46,228`, `MyWalletsTool.cs:130`, `SorchaResources.cs:161` | Fallbacks and text |
| UI | `Pages/Wallets/CreateWallet.razor:55-80,208`; `RecoverWallet.razor:39-41,129`; `WalletLinkForm.razor:17,97`; `ParticipantViewModels.cs:131`; `CreateRegisterWizard.razor:611`; `HaipLocalReceiveService.cs:83-93` | Recommended label, defaults, Ed25519-only local receive |
| Demo / walkthroughs | `Sorcha.Demo` (`DemoConfiguration.cs:83`, `WalletApiClient.cs:39`, `ParticipantManager.cs:36`); `SorchaWalkthrough.psm1:946,996,1178,1272,1488,2395`; walkthrough `setup.ps1` / `config.json` files; `demos/AIAS/lib/HolderPresentation.ps1:102-104` | Defaults and literals |
| Cryptography (dead) | `Core/KeyManager.cs:107-109`; `TransactionHandler/Core/Transaction.cs:101` | Ed25519 (remove, F12) |

Not yet swept: the test projects (71) for assertions that encode the old default. That list is needed
before PR 2, and each such test is named in its PR.
