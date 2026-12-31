# Feature Specification: Post-quantum default cryptography (SEC-016)

**Feature Branch**: `198-pqc-default-crypto`
**Created**: 2026-12-31
**Status**: Approved. Decisions recorded 2026-12-31 (see "Decision outcomes"). Phase 1 done; Phases 2–5 in progress.
**Input**: Move Sorcha's default cryptography off Ed25519, X25519 and P-256 onto NIST post-quantum
algorithms (ML-DSA-65 signatures, ML-KEM-768 key wrapping), adding the features the defaults need,
while keeping everything already on a ledger verifiable and readable. Carries out SEC-016; depends on
SEC-018.

Companion documents: [`research.md`](research.md) (sources, inventory, measurements, contradictions) ·
[`design.md`](design.md) (key model, ledger contract, migration, PR plan) ·
[`measurements/`](measurements/) (benchmark harness and baseline).

## Why now

As of 30 Dec 2026, NIST (read) treats elliptic curves under 384 bits, including P-256 and Ed25519, as
**deprecated now**. They are **disallowed after 31 Dec 2027**, except for verifying or recomputing data
that is already protected. RSA and P-384+ are deprecated after 2028. NIST names **ML-DSA-65** and
**ML-KEM-768** as its default parameter sets.

The published position is "deprecated, migrate now", not "broken".

Not read: the USG joint statement (the page refused the fetch) and NCSC's 1 Dec advisory. See
research §1.

## User Scenarios & Testing

### User Story 1 — Confidentiality is post-quantum by default (P1)

A participant submits an action on an encrypted register. Each recipient's payload key is wrapped with
that recipient's **ML-KEM-768 encryption key**, which is separate from their signing key. Ciphertext
copied today cannot be opened later by a quantum adversary. A recipient with no PQC encryption key
causes a refusal that names them. It never causes a classical wrap or plaintext.

**Why P1**: ledger data is replicated and permanent. Harvest-now-decrypt-later is the only threat here
that cannot be fixed afterwards.

**Acceptance**:
1. A fresh wallet has an ML-KEM-768 encryption key published on its participant record. No algorithm
   was specified.
2. A three-party workflow on an encrypted register with only PQC keys: each recipient decrypts only
   their own fields, and an outsider decrypts none.
3. A recipient without a PQC encryption key is refused with a message naming them. The register stays
   encrypted and nothing is written.
4. A register-resolver failure, such as an empty batch response, is refused and never stored as
   plaintext (#1581).
5. A payload wrapped to X25519 before the change still decrypts.

### User Story 2 — Signatures are post-quantum by default (P1)

Users, organisations, validators, dockets, votes, receipts, genesis and governance all sign with
ML-DSA-65 unless an operator chooses otherwise. Every signature on a register can be re-verified from
the register's own data. Ed25519 signatures made before the change still verify.

**Acceptance**:
1. A fresh install creates user, organisation and validator wallets as ML-DSA-65 + ML-KEM-768, with no
   algorithm specified anywhere.
2. Docket and genesis signatures verify as ML-DSA-65, using the algorithm and public key stored with
   them.
3. Ed25519 transactions sealed before the change still verify on replay, sync and audit.
4. A wallet restored from its recovery phrase gets back the same signing, purpose and encryption keys,
   and reads old payloads.

### User Story 3 — Classical only where a standard forces it (P1)

A PQC-primary organisation issues, and a PQC-primary holder presents, a credential over OpenID4VC with
ES256 at the boundary. Classical algorithms are used for new signing or key wrapping only on the named
boundary list (research §7), and CI enforces that.

**Acceptance**:
1. An ML-DSA-65 org issues an SD-JWT VC over OID4VCI signed ES256. An ML-DSA-65 holder presents it, and
   the verifier accepts.
2. A CI check fails on a classical default, or on new classical signing or wrapping outside the
   allowlist. The test plants a violation and watches the check fail.

### User Story 4 — No silent algorithm (P2)

A missing or unknown algorithm is an error on every path. It is never Ed25519 by default.

**Acceptance**: each path in research F4–F6 is tested with an absent algorithm, an unknown algorithm
and a hyphen/underscore variant. Each gives a typed error, or the same result as the canonical name.

### User Story 5 — Reduced attack surface (P2)

No BLS endpoint is reachable in the default configuration, and dead Ed25519-only stubs are gone.

### Edge cases

- A register whose policy accepts only Ed25519 receives an ML-DSA signature. It is refused under Strict
  (SEC-018), and the operator must govern the policy first (no lock-out, design §5).
- Mixed-version validators: producers must not emit ML-DSA until every validator runs the new code
  (design §4.8).
- A docket of 1,000 PQC transactions exceeds the 4 MB gRPC default. A byte cap and explicit limits are
  required (research §6).
- An existing Ed25519 wallet with no encryption key, on a non-reset installation, cannot receive on a
  PQC-only register until it is upgraded with its phrase (design §6).
- SLH-DSA wallets take 1.2–2 s per signature. They are not offered for validator or system wallets.

## Requirements

- **FR-001** One algorithm registry (name, aliases, purpose, status, sizes). Every algorithm list in
  `src/` resolves through it. Status is edited in one place only.
- **FR-002** One setting each for the default signing and the default encryption algorithm, validated
  at startup. No other hard-coded default exists.
- **FR-003** A missing, unknown or wrong-purpose algorithm is an error. No fallback to Ed25519.
- **FR-004** Every wallet and organisation has an ML-KEM-768 encryption key, separate from its signing
  key. It is derived from the same recovery phrase at its own derivation context and published on the
  register **with a key-binding statement signed by the wallet's signing key**, which the validator
  verifies. An unbound encryption key is never used. A test publishes a substituted KEM key and expects
  refusal.
- **FR-005** Payload keys are wrapped to the encryption key. When a recipient has no acceptable PQC key,
  the submission is refused, unless the register's policy explicitly allows classical wrapping. A
  recipient is never silently downgraded and data is never stored in plaintext.
- **FR-006** Old wraps decrypt and old signatures verify, indefinitely: X25519 sealed box,
  Ed25519 / P-256 / RSA. New use of those algorithms is impossible outside the boundary list.
- **FR-007** ML-DSA-65 is the default for user, org, validator, docket, vote, receipt, genesis,
  governance and system wallets.
- **FR-008** The algorithm and public key of every ledger signature are stored with it, so a PQC
  signature is re-verifiable from the register alone.
- **FR-009** The create-wallet screen recommends ML-DSA-65. Classical options sit under "Advanced, for
  compatibility" with a plain explanation. The encryption key is created automatically. ML-KEM-768 is no
  longer offered as a standalone wallet.
- **FR-010** For **new registers only**, `CryptoPolicy.CreateDefault()` accepts PQC and marks Ed25519 and
  P-256 deprecated. It becomes Strict once SEC-018 ships. Existing registers keep their policy.
- **FR-011** BLS threshold signing is removed: endpoints, provider, native dependency, CLI and UI.
- **FR-012** The boundary list (research §7) is CI-enforced. Every entry names its forcing standard and
  a review date.
- **FR-013** ML-DSA-65 and ML-KEM-768 pass published NIST ACVP test vectors.
- **FR-014** Before and after figures for transaction size, docket size and signing time are recorded
  with the harness in `measurements/`.
- **FR-015** Docs match shipped behaviour: README, STANDARDS.md, `docs/security-model.md`,
  `docs/reference/maturity-and-limitations.md`, `docs/architecture.md`, `llms.txt`, public pages and MCP
  descriptions. They state plainly that re-wrapping cannot protect ciphertext already copied.
- **FR-016** Keys, seeds and phrases are never logged. Private-key and shared-secret buffers are zeroed
  after use.

### Key entities

- **AlgorithmDescriptor**: the registry entry.
- **WalletEncryptionKey**: wallet, algorithm, public key, encrypted private key, key version, status.
- **ParticipantRecord v2**: per-address `encryption` block.
- **WrappedKey v2**: adds `wrapVersion` and `keyVersion`.
- **Ledger signature** `{algorithm, publicKey, signature}`: on transactions and the docket proposer.

## Success Criteria

These are the brief's acceptance criteria. Every test exercises the real services, never a re-creation of
the rule.

- **SC-001** A fresh install creates user, org and validator wallets with ML-DSA-65 signing and ML-KEM-768
  encryption keys, with no algorithm specified anywhere.
- **SC-002** A multi-party workflow runs on an encrypted register using only PQC keys. Each recipient
  reads only their own fields, and an outsider reads none.
- **SC-003** Docket and genesis signatures verify as ML-DSA-65.
- **SC-004** A phrase-restored wallet gets back the same signing and encryption keys and reads old
  payloads.
- **SC-005** Ed25519-signed transactions and X25519-wrapped payloads from before the change still verify
  and decrypt.
- **SC-006** A recipient without a PQC encryption key causes a refusal, not a downgrade or plaintext.
- **SC-007** A missing or unknown algorithm is an error on every trap-4 path.
- **SC-008** A PQC-primary org issues, and a PQC-primary holder presents, over OpenID4VC with ES256 at the
  boundary.
- **SC-009** The CI check fails on a deliberate classical violation outside the boundary list.
- **SC-010** No BLS endpoint is reachable by default.
- **SC-011** ML-DSA and ML-KEM pass NIST test vectors.
- **SC-012** Before and after figures are recorded for transaction size, docket size and signing time.
  The baseline is in `measurements/baseline-2026-12-31.md`.

## Assumptions

- The repo is pre-release. n1 and tiny may be wiped and re-genesised. No other installation is assumed
  resettable.
- BouncyCastle 2.7.0 stays the PQC provider (research F13). No new primitives are written.
- XChaCha20-Poly1305, AES-256-GCM, SHA-256, BLAKE2b, HKDF and the HMAC service tokens are out of scope.
- SEC-018 is designed and approved separately. This feature only changes defaults for new registers.

## Decisions required (Stuart)

Each has a recommendation. Nothing beyond Phase 0 starts until these are answered.

| # | Question | Recommendation |
|---|---|---|
| D1 | Which task builds the algorithm registry, SEC-016 or SEC-018? | **SEC-016 Phase 1, as PR 1.** SEC-018 consumes it, so there is one registry. |
| D2 | May participant record **v2**, wrap **v2** and stored signer identity (`Signatures[]` with algorithm and public key) be added to the ledger contract? All are additive and omit-when-null, with no existing hash moved. | **Yes.** Without it, ML-DSA transactions cannot be re-verified from the register (research F1). |
| D3 | Persist each signature's public key on the ledger (+2.6 KB per tx), or resolve it from participant records and the roster at verify time? | **Persist.** Third-party verification from a copy of the register is the core claim. Resolution would depend on later state. |
| D4 | Should votes switch from the system wallet's primary key to the slot-102 docket-signing key, and should consensus verify locally instead of through wallet `/verify`? | **Yes to both**, as a separate prerequisite PR with a multi-validator test. Peer verification looks broken today (research F8). |
| D5 | **Key custody** (fixes F2, where PQC wallets cannot sign at any derivation path, and F3, where original and restored purpose keys differ). **(A)** At create or restore time, while the phrase is in hand, derive and store (encrypted) the primary, purpose and slot-110 encryption keys, and keep no seed. **(B)** Store a service-encrypted BIP39 seed and derive on demand. B is mnemonic-equivalent custody and reverses Feature 060 and the constitution's "never store mnemonics". Restored wallets already do B today, an existing inconsistency. | **A.** A purpose context added later needs the phrase re-entered. No random, non-phrase KEM keys. Existing wallets upgrade by re-entering the phrase. |
| D6 | Which key signs OID4VCI / HAIP credentials for a PQC-primary org? **(A)** the slot-106 ES256 co-key that the org X.509 cert already certifies; **(B)** the existing rotatable VC-issuance key, derived as P-256 instead of Ed25519. Both fix #1699 and the EdDSA-vs-advertised-ES256 mismatch. | **Decide after reading** `IssuanceKeyService` rotation and the #1759 status-list signer, which I have not read and which A may break. Leaning **B**, because it keeps `#vc-issuance-{n}` rotation intact. ML-DSA signs ledger and governance data only. |
| D7 | Native (non-OID4VC) Sorcha credentials: ML-DSA-signed JOSE now, or ES256 until RFC 9964 identifiers are adopted by verifiers? | **ES256 for now** (boundary B1). Revisit when RFC 9964 has been read and verifier support exists. |
| D8 | DID documents for PQC keys: JWK with the RFC 9964 key type, or wait? | **Publish ML-DSA keys as JWK per RFC 9964** once it is read and confirmed (Phase 3). Never use an unregistered multicodec. |
| D9 | Hybrid signatures or hybrid key wrapping? | **Neither by default** (design §1). Wrap v2 is versioned so a composite could be added later. |
| D10 | Remove BLS entirely (endpoints, provider, MCL package, CLI command, UI panel) rather than disable it? | **Remove.** No consensus use; the UI calls a non-existent route; pairing-based. |
| D11 | The hand-built secp256k1 ZK inclusion and range-proof providers (Pedersen / Schnorr / "Bulletproof-style"): remove, disable, or list as a boundary? | **Remove the range proofs** (no caller). **Disable the ZK inclusion endpoints by default** and open an issue. They are hand-written cryptography on a quantum-vulnerable curve. Plain Merkle inclusion proofs remain. |
| D12 | Azure Key Vault RSA-OAEP-256 wrapping of wallet DEKs (long-lived confidentiality): in scope? | **Boundary B9 with a review date of 2027-06-30.** Note RSA-2048 is the default. Revisit when KV offers ML-KEM or symmetric KEKs (Managed HSM). |
| D13 | TLS / mTLS key exchange and P-256 workload and peer certs: in scope? | **Separate task.** The task would enable the IETF hybrid `X25519MLKEM768` TLS group in Caddy and Kestrel. Whether either supports it in the deployed versions is **unchecked**. Boundary B10 until then. |
| D14 | SLH-DSA: user and org wallets only, not validator or system? | **Yes.** Signing takes 1.2–2.0 s (measured). |
| D15 | n1 and tiny: clean re-genesis with an ML-DSA-65 ceremony on your machine rather than any migration? | **Yes, re-genesis.** It is the same cost as previous anchor changes, and every prior register on them goes. |
| D16 | Phase 4: build ML-DSA-87 / ML-KEM-1024 (CNSA 2.0)? Measured costs: ML-DSA-87 signature 4,627 B and public key 2,592 B, sign ≈0.7 ms; ML-KEM-1024 ct 1,568 B. Effort: about 2–3 days with the registry in place (append enum values, registry entries, the address set, tests, vectors). | **Defer.** Make them selectable only when a customer needs CNSA 2.0. |
| D17 | The docs-correction patch (found; research §2) describes **today's** classical defaults and still applies cleanly. Land it now as an interim honesty fix, separate from SEC-016, or hold it for Phase 5? | **Land it now as its own docs-only PR**, after fixing its one wrong claim (the HAIP co-key, C3). It makes the public docs true today. Phase 5 then rewrites the same files for the new defaults. |

## Decision outcomes (Stuart, 2026-12-31)

Recorded from the decision form. Every recommendation above was accepted except:

- **D16 changed: build ML-DSA-87 and ML-KEM-1024 in Phase 4.** They are selectable options, not
  defaults, added through the registry: append `WalletNetworks` values, registry entries, the ws2 address
  set, policy names, ACVP vectors, and the UI's "advanced" group. Do not claim CNSA 2.0 compliance until
  every CNSA path uses them.
- **D17: land the docs-correction patch now** as its own docs-only PR, with the HAIP co-key claim fixed.

**Second decision (Stuart, 2026-12-31, after Phase 1):**

- **SLH-DSA-192s becomes a `SignatureAlgorithm` member.** The `register-governance-v1` approval schema
  is updated with it. That moves the blueprint's publication id, which is accepted: no operator publish
  is needed, because the network is re-genesised.
- **Phases 2–5 proceed without stopping between phases.** Ask again before the genesis ceremony
  (key material on Stuart's machine) and before wiping n1 and tiny.
- **One clean re-genesis of n1 and tiny, at the end.** Sorcha is the only installation. So:
  - design §4.8's network-wide `MinValidatorVersion` gate is not built. The rule "deploy validators
    first" still holds for the one deploy;
  - design §6's "upgrade wallet" flow for pre-existing Ed25519 wallets is not built;
  - legacy **verify** and **decrypt** stay, with tests: v1 wraps, `ws1` signatures,
    `LegacyEnvelopeDecryptor`. The brief requires them, and they cost little.
- **Rotation path (design §3.5), settled:** the encryption key stays at the fixed slot-110 path. The key
  version is carried in the HKDF info: version 1 uses `"Sorcha PQC key generation v1|ML-KEM-768"`
  (unchanged), and version *n* > 1 appends `"|kv<n>"`. The reflection test that every context resolves
  under `m/44'/0'/0'/0/` is unchanged.

**Note on D3 (Stuart):** "Is this not the role of the participant record, unless of course they are
individual users?"

The answer is that a participant record **publishes** a key, but it cannot be the only thing used to
**verify** a signature. Four reasons:
1. **Not every signer has a record.** Validators, system wallets and the genesis ceremony key are not
   participants. An open participant who is late-bound (Feature 103) has no record when they sign.
2. **Records change.** Rotation and revocation replace the record. Verifying a five-year-old transaction
   would mean reconstructing the record as it stood at that ledger position. That is possible, but it
   puts every audit at the mercy of the history of a second document stream.
3. **Self-contained evidence.** A verification bundle or a register copy must verify without
   cross-reference lookups (research F1).
4. **A binding check is still needed.** The persisted key is checked against the address: the `ws2` hash,
   or the `ws1` embedded key. For participants it is also checked against their record when one exists.
   Persisting the key adds evidence; it does not replace the participant record as the place keys are
   published and discovered.

The cost is about 2.6 KB per ML-DSA transaction. A future optimisation could store a key once per
docket and reference it, without changing what is verifiable.
