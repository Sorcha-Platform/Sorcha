# Tasks: SEC-016 — post-quantum default cryptography

Phase 0 is done (spec, research, design; decisions recorded 2026-12-31). PR numbers refer to
`design.md` §8. Status: 📋 not started · 🚧 in progress · ✅ merged.

Rules for every task:
- One concern per PR, `[SEC-016]` in the title.
- Tests exercise the real services, never a re-creation of the rule.
- Never weaken or delete a failing test to get green. A test that encodes the old default is named in
  the PR.
- Never log keys, seeds or phrases.
- Do not touch n1 or tiny without asking.

## Phase 0 — design

| ID | Task | Status |
|---|---|---|
| T001 | Inventory, design, measurements, decisions (#1798) | ✅ |
| T002 | Land the docs-correction patch with the HAIP co-key claim fixed (D17, #1799) | ✅ |
| T003 | Align `design.md` with the decisions (D5 = A, D11, D16); this file (#1800) | ✅ |

## Phase 1 — safe groundwork

| ID | PR | Task | Status |
|---|---|---|---|
| T010 | 5 | #1581: failing test first. An empty or failed batch key lookup on an encrypted register must be refused, never written in plaintext. Every disclosed wallet must appear in the resolved set. If the test passes unchanged, retract the claim. | ✅ #1802 |
| T011 | 1 | `AlgorithmRegistry` in `Sorcha.Cryptography`: descriptors, aliases (legacy underscore names, `NIST-P256`, `RSA-4096`, `P-256`, `ES256`), purpose, status, sizes, fail-closed `Resolve`. **No caller changes.** | ✅ #1805 |
| T012 | 1 | Characterisation tests pinning what each existing list accepts and rejects today: `AlgorithmMapper`, `ValidationEngine` set, `TransactionValidator`, `CryptoPolicy.KnownAlgorithms`, `SignatureAlgorithmConverter`, the genesis file and the `wrappedKeys[].algorithm` spellings. | ✅ #1805 |
| T013 | 1b | Route the validator lists through the registry, with each acceptance delta listed. First confirm whether `TransactionValidator` runs inside `ConsensusEngine`. | ✅ #1810 |
| T014 | 2 | `Cryptography:DefaultSigningAlgorithm` / `DefaultEncryptionAlgorithm` settings with startup validation. Values stay at today's behaviour. | ✅ #1808 |
| T015 | 2 | Wallet `SignTransactionResponse.Algorithm` (additive, canonical name). Then remove client `?? "ED25519"` fallbacks, which now fail on absence. Each `Enum.TryParse<SignatureAlgorithm>(…) ? … : ED25519` fallback becomes a registry resolve that throws. Before making enum fields required on read, check that sealed payloads always carry them and that canonical bytes don't move. | ✅ #1808 |
| T016 | 3 | Remove BLS: Validator endpoints and models, `BLSThresholdProvider`, the `Nethermind.MclBindings` package, CLI `validator threshold`, Refit methods, UI panel and service, gateway route, docs. Add a 404 test. Name every deleted test. | ✅ #1801 |
| T017 | 3b | Remove dead `KeyManager`, `Transaction.SignAsync` and `RangeProofProvider` (D11). Disable the ZK inclusion endpoints by default and open an issue. | ✅ #1804 (issue #1803) |
| T018 | 4 | `scripts/check-classical-defaults.ps1` + `.classical-crypto-boundary-allowlist`: a ratchet seeded from research Appendix A and the §7 boundary list, plus a CI workflow. Prove it catches a planted violation. | ✅ #1807 |
| T019 | 6 | NIST ACVP vectors for ML-DSA-65 (keyGen, sigGen, sigVer) and ML-KEM-768 (keyGen, encapDecap). Fetch from NIST's published repository, pin the commit, record provenance. Report the groups that ran and those skipped, and why. | ✅ #1806 |

### Phase 1 — what did not land, and follow-ups

- **T013:** `SignatureAlgorithmConverter` does not call the registry directly. Referencing
  `Sorcha.Cryptography` from `Sorcha.Register.Models` would pull libsodium (`Sodium.Core`, native)
  into the Wallet PWA (`check-wasm-safe.ps1` misses it: it checks direct package references only). A
  test pins that every spelling the converter accepts resolves in the registry to the same algorithm.
  Follow-up: move the registry (pure managed code) into a zero-dependency leaf project.
- **T013:** `SLH_DSA_192s` is NOT in the `SignatureAlgorithm` enum. The enum is copied into the
  `register-governance-v1` approval schema, so adding a member changes that system blueprint, moves its
  publication id (CLAUDE.md pattern 22) and needs an operator publish on each node (pattern 27).
  Awaiting Stuart's decision.
- **T013 is consensus-affecting:** `ValidationEngine.ValidateCryptoPolicy` now accepts more spellings
  (`P-256`, `ES256`, `RSA`, `SLH-DSA-192s`, …). Upgrade every validator together before mixed nodes can
  see one. Not deployed.
- Underscore spellings (`ML_DSA_65`) pass the policy rule but fail signature verification
  (`VAL_SIG_001`) because `AlgorithmMapper` lacks them. Fails closed; pinned by a test.
- MCP `WalletSignTool` posts to an unmapped route (#1809). ZK inclusion endpoints are off by default
  (#1803).
- The classical-defaults ratchet (T018) stands at 57 lines across 31 files. The remaining UI, CLI, MCP,
  demo and governance-model defaults are listed there.

## Phase 2 — encryption first

PRs 7, 8 and 9 run one after another: each amends Wallet `InitialCreate` (CLAUDE.md §19).

| ID | PR | Task | Status |
|---|---|---|---|
| T020 | — | `SLH_DSA_192s` appended to `SignatureAlgorithm`; `register-governance-v1` approval schema updated; contract test and blueprint golden vector regenerated knowingly | ✅ #1813 |
| T021 | 7 | Failing test first for F3 (original and restored wallets derive different purpose keys); retract if it passes. Then derive-at-creation `WalletDerivedKey` (D5 = A), fixing F2/F3; the stored seed is no longer written on restore | ✅ #1814 |
| T022 | 8 | Encryption key (slot 110, `sorcha:envelope-encryption`), storage, participant-record v2 with key-binding statement, resolver | ✅ #1816 (key, storage, decrypt routing), #1818 (record v2, validator binding checks — consensus-affecting). Holder keys moved to T023 (#1820) |
| T023 | 9 | Wrap v2, decrypt dispatch on recorded algorithm, `LegacyEnvelopeDecryptor`, refusal policy | ✅ #1819 (wrap v2), #1820 (F137 holder keys carry the bound KEM key), #1821 (invitations wrap to the org's KEM key, token v2), #1822 (refusal policy + governance signer gate) |
| T024 | #1824 | Local Docker: core suite + `EncryptionAtRest` with recreated databases (not n1). Run 2027-01-01: 14 pass, 2 skip by design, CyberEssentialsUac + CredentialLifecycle conformance fail locally only (status-list origin needs HTTPS — not Phase 2; those acceptance checks unverified locally). EncryptionAtRest 24/0 after #1824 (org-wallet Owner; new P3.8: every stored wrap ML-KEM-768 v2, mutation-tested). Node tally 20/20 wraps ML-KEM-768 v2; 0 plaintext in 2,350 Mongo docs. Not exercised live: classical/P-256 refusal, `allowClassicalKeyWrap`, propose / crypto-policy / server-signed approve, invitations. **Open decision:** registers owned by a personal wallet cannot be governed under `GovernanceSignerGate`. | ✅ |

### Phase 2 — review findings and what remains

Both independent reviews found real holes before merge; all were fixed in the same PRs:
- **Binding forgery (#1816):** the raw-digest sign endpoint could sign a binding digest. The binding is now a
  context signature (Ed25519ctx, FIPS 204/205 context), which no sign endpoint produces.
  **P-256 cannot bind** (ECDSA has no context mode), so P-256 wallets hold no envelope key and, under the
  default policy, cannot receive wrapped payloads — pending Stuart's confirmation.
- **v1 downgrade (#1818):** a v1 record could name another wallet's address with the publisher's key.
  `VAL_PARTICIPANT_003` (key must encode or hash to the address) now applies to v1 as well.
- **Governance confused deputy (#1822):** crypto-policy, disable-dev-mode, propose and server-signed
  approve made the Register sign as Owner for any authenticated caller. Now gated to an Administrator of
  the owning org (`GovernanceSignerGate`).
- **Legacy `POST /api/actions/` (#1822):** wrapped classically with no policy check; now refused unless the
  register is DevMode or opts in.

Still open: `POST /api/registers/{id}/blueprints/publish` signs as Owner without the gate; binding
replay / key-version rollback and restore deriving only key version 1 (settle with rotation);
`RecoveryKeyService` / `PayloadManager` classical wraps (no production caller); #1815 (P-256 co-key)
blocks F137 for ML-DSA and P-256 wallets; org-DID pattern rejects `0` in addresses (needs an issue).

## Phase 3 — signatures

PR 10 is split so each part is one reviewable concern: **10a** persists signer identity (additive, no
rule changes); **10b** changes the submission rules (consensus-affecting, based on master); **10c**
makes the sign API and the gRPC enum carry every algorithm (based on master); **10d** re-verifies a
stored document and enforces `Signatures[0]` ↔ `Signature` agreement (depends on 10a).

| ID | PR | Task | Status |
|---|---|---|---|
| T030 | 10a | Golden vectors captured on master first: Merkle leaf / root and docket hash through the real projection; legacy transaction and docket JSON under every options set in use; legacy BSON from the real mapper and class maps | 🚧 #1826 |
| T031 | 10a | `LedgerSignature { algorithm, publicKey, signature }`; `TransactionModel.Signatures[]` and `DocketHeader.ProposerSignature`, omit-when-null (JSON attribute, Mongo `BsonIgnoreIfNull` / class map) | 🚧 #1826 |
| T032 | 10a | Every hop: validator projection (canonical algorithm name), `DocketModel`, client and server `WriteDocketRequest`, `new DocketHeader`, client `DocketResponse`, Mongo document + mapper + `LedgerSignature` class map, Peer relay copy and replica `BuildDocketModel`. The Peer carries the ledger-shaped proposer signature but does not enforce it (genesis docket is signed by the primary key; PR 11), and its genesis-docket roster fallback ignores the ledger shape. Peers deploy first | 🚧 #1826 |
| T033 | 10b | Submission rules: algorithm via `AlgorithmRegistry` (fail-closed) in the signature rule, `VAL_BP_002` (no longer skips) and routing attestation; `VAL_SIG_004` anchors a `ws1`/`ws2` `SignedBy` claim to the signing key | 🚧 #1827 |
| T034 | 10c | `SignTransactionResponse.Algorithm` required; last sign-path `?? "ED25519"` removed; proto `WalletAlgorithm` gains PQC values (appended); unknown/`Unspecified` is an error | 🚧 #1828 |
| T035 | 10d | Stored-document re-verifier (both shapes; legacy `ws1` by network byte; legacy `ws2` and P-256 `ws1` reported unverifiable); `Signatures[0]` must agree with `Signature` at the Register docket write; direct submit refuses unverifiable signer identity | 🚧 #1829 |
| T036 | 10e | `validator.proto` `Signature.signed_by` (appended) mapped both ways, so confirming validators see the signer claim. Found: proto `Transaction` carries no sequence number / previous tx id / recipients, so confirmers report `VAL_REPLAY_001` (pre-existing) | 🚧 #1830 |

PR 11 is a stack, one concern each: **11a** local consensus verification + roster algorithm (based on
master); **11b** votes and genesis on `sorcha:docket-signing`, Peer proposer enforcement (on 11a);
**11c** sequence / previous-tx / recipients over gRPC, confirmer sequence semantics, multi-validator test
(on 11b).

| ID | PR | Task | Status |
|---|---|---|---|
| T037 | 11a | `ConsensusSignatureVerifier`: raw docket digest, registry resolve (fail closed), Active `sorcha:docket-signing` roster key, algorithm agreement; `ConsensusEngine` proposer + votes and `DocketConfirmer` routed through it; docket hash + Merkle recomputed; structural fallback removed; `ValidatorRosterEntry.Algorithm` required on read; `WalletIntegrationService` algorithm via registry; second genesis refused | 🚧 #1832 |
| T038 | 11b | Votes sign `VoteDigest` (domain-tagged; decision and voter id bound) with `sorcha:docket-signing`; `GenesisManager` signs docket 0 with it; `WalletIntegrationService` signs via `SignData` + context, `GetDerivedKey` retired. The Peer gate was split out (T038b) | 🚧 #1833 |
| T038b | 11d | Peer replication gate: enforce the ledger-shaped proposer signature against the roster as of N−1 (shared resolver), bind content, fail closed (review F1–F4, F9) | 🚧 |
| T039 | 11c | `validator.proto` `Transaction` carries `sequence_number` / `previous_transaction_id` / `recipients_wallets` (appended), mapped both ways; sequence numbers claimed per transaction (idempotent re-validation, replay and gap refused); real three-validator test over in-process gRPC for ordinary, governance- and genesis-shaped dockets | 🚧 #1834 |

PRs 12–14 get their rows here when they start.

## Phases 4–5

Tracked in `design.md` §8 (PRs 15–16). Each phase gets its own task block here when it starts.
Before PR 12 flips the default, prove a real ML-DSA transaction's stored label survives the converter
and verification end to end (underscore names fail `AlgorithmMapper` today).
