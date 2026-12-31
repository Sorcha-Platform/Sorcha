---
title: Sorcha Security Model
description: How Sorcha produces cryptographic evidence — selective disclosure, post-quantum posture, the classical boundary at HAIP, the trust anchor model, and the gaps named honestly.
standards:
  - ML-DSA (FIPS 204)
  - HAIP 1.0
  - W3C Verifiable Credentials Data Model 2.0
  - OAuth 2.0
last_updated: 2026-09-22
---

# Sorcha Security Model

Sorcha's security posture is best described as: *evidence over assertion, post-quantum where you choose it, classical by default today, and honest about the gaps.* This document is the reviewer-facing companion to [`STANDARDS.md`](../STANDARDS.md). The standards file says **what** Sorcha implements. This file says **why** the architecture takes the shape it does and **where** it stops.

## The Core Claim

A Sorcha workflow produces evidence, not assertion. Every action is signed by a key the participant controls. Every register entry is Merkle-chained to the entry before it. Every disclosure is scoped by a per-recipient symmetric key — the platform itself cannot read what it was not given the key for. A reviewer with a copy of the register and the relevant public keys can verify every step independently, without trusting Sorcha or any operator.

This is the architectural property the rest of the document derives from. Selective disclosure, post-quantum cryptography, the trust anchor model — all of them are mechanisms in service of *third-party-verifiable evidence*.

## Selective Disclosure — Architectural, Not Policy

Most platforms enforce data scoping through access control: the data is in a database, the database is open to the platform, the platform allows or denies queries based on a policy table. The data is *technically* accessible to the platform; the platform *chooses* not to expose it.

Sorcha enforces data scoping cryptographically. The mechanism is JSON Pointer paths inside an SD-JWT VC envelope, plus per-disclosure salts plus per-recipient symmetric key wrapping. When an action is submitted, the submitter encrypts each disclosable field with a key derived for the intended recipient. The platform stores the ciphertext, hashes it into the docket, and routes it — but if the platform was not given the key, it *cannot* decrypt the field. This is an architectural property, not a policy one.

The implementation lives in `src/Common/Sorcha.Cryptography/SdJwt/` and conforms to the W3C Verifiable Credentials Data Model 2.0 with the SD-JWT VC profile. JSON Pointer is the disclosure addressing mechanism — paths like `/buyer/contact/email` rather than schema-derived field IDs.

**What this means for a regulator or auditor:** disclosures to you are cryptographic proof, not platform-asserted views. If the platform were compromised tomorrow the disclosures you received yesterday remain valid; the platform never had the keys to forge a different disclosure on your behalf.

**What this does not protect against:** the *aggregate inference* threat — see the next section.

**What the sealed envelope still reveals, and what is governed.** A disclosure group's ciphertext is protected by an AEAD cipher (XCHACHA20_POLY1305); before 2026-09-22 each group's transaction also carried, in the clear, an unsalted SHA-256 of the group's plaintext and the plaintext list of disclosed field names (issues #1695 and #1684 L1 — a confirmation oracle and a disclosure-shape leak, respectively; the hash was cryptographically redundant against the AEAD tag, and the field names are recoverable from the plaintext once a recipient decrypts their own group). Both are dropped for every transaction sealed after that date; a transaction sealed before it keeps them forever, because the ledger is immutable. What every reader of a transaction — both counterparties, the register owner, and every replica including a SyncOnly node party to nothing — still necessarily sees: the sender, the timing, the number of disclosure groups, each group's ciphertext size, its position in the chain, and each group's recipient wallet address(es) (`wrappedKeys[].walletAddress`, needed so a node knows whom to notify). That last one is a governed, per-register choice rather than a fixed platform default: `RegisterPolicy.DisclosureMetadata` is `public` (today's behaviour, and the only implemented value) or `minimal` — additionally withholding recipient addresses, so group membership is discoverable only by trial decryption. `minimal` is **reserved and refused at policy-set time**; it is not implemented because it requires moving recipient notification from server-side resolution to client-side scanning, a separate and larger piece of work.

## The Aggregate Inference Threat

Selective disclosure protects individual fields. It does not protect against an adversary who:

1. Receives a series of legitimate disclosures over time, and
2. Cross-references those disclosures with external data sources, and
3. Infers values they were not directly disclosed.

This is a real and named threat. It is not a flaw in the cryptography — it is a property of the use case. A long-running disclosure relationship inevitably leaks information through *which* fields are disclosed, *how often*, and the *side channels* of timestamps and request patterns.

Sorcha's architectural answer is to make these side channels visible — every action is logged, every disclosure has a recipient identifier, every workflow has a counted set of disclosures. A workflow designer can inspect, before going live, what an attacker observing the disclosure surface could infer. This is operational hygiene, not a cryptographic property.

For workflows where the aggregate inference threat is unacceptable (statistical disclosure of individuals from aggregate query results, for example), Sorcha is the wrong tool. Use a system designed for differential privacy.

## Post-Quantum Posture

Post-quantum cryptography (PQC) is implemented and available per wallet. **It is not the default.** A deployment that changes nothing signs with classical algorithms.

Three NIST-standardised algorithms are implemented:

- **ML-DSA-65** (NIST FIPS 204, the Module-Lattice Digital Signature Algorithm) — signs actions when the participant's wallet uses it, alone or as the post-quantum half of a hybrid wallet. Implemented in `src/Common/Sorcha.Cryptography/Core/PqcSignatureProvider.cs`.
- **SLH-DSA-128s / 192s** (NIST FIPS 205, stateless hash-based signatures) — an alternative that does not rest on lattice assumptions. Same file.
- **ML-KEM-768** (NIST FIPS 203, the Module-Lattice Key Encapsulation Mechanism) — wraps a disclosure group's symmetric key when the recipient's wallet is ML-KEM-768. Implemented in `src/Common/Sorcha.Cryptography/Core/PqcEncapsulationProvider.cs`.

What each path uses today:

| Path | Default | Post-quantum option |
|------|---------|---------------------|
| Action signatures | ED25519 | ML-DSA-65 or SLH-DSA, chosen per wallet |
| Disclosure key wrapping | The recipient wallet's algorithm (ED25519 by default) | ML-KEM-768 recipient wallet |
| Docket signatures | ED25519; the validator's system wallet is always created with it | Not offered at creation. System-wallet recovery accepts an algorithm, but post-quantum docket signing has not been verified |
| Service and user access tokens | HMAC-SHA256 (symmetric) | Not applicable |
| HAIP wire boundary | ES256 / EdDSA | None; HAIP 1.0 requires classical |

ML-DSA-87 and ML-KEM-1024 are not implemented. CNSA 2.0 requires those parameter sets, so Sorcha is **not** CNSA 2.0 compliant.

The reason the post-quantum posture matters here is the *long product lifetime* of the records Sorcha produces. A Digital Product Passport for a steel beam needs to remain verifiable in 2056. A municipal benefits decision needs to remain auditable in 2050. Today's classical signatures may not be safe over those horizons. For records like these, choose post-quantum or hybrid wallets, and note that the dockets that seal them are still signed with ED25519.

## The Classical Boundary at HAIP

At the HAIP wire boundary, signatures are always classical, even for a post-quantum wallet. HAIP 1.0 (OpenID Foundation, December 2025) standardises classical signature suites at the wallet ecosystem boundary — ES256 and EdDSA. The EU Digital Identity Wallet, the GOV.UK Wallet, and every other HAIP-conformant holder wallet expects classical signatures. Sorcha cannot ship post-quantum at this boundary because the consumers cannot verify it.

Which key signs today: when the organisation has a **VC-issuance key**, OpenID4VCI credentials are signed with it (`kid` `did:sorcha:org:…#vc-issuance-n`). That key is derived from the organisation's master key (Feature 083) and is created as **Ed25519 whatever the organisation wallet's own algorithm is**, so those credentials are EdDSA-signed. If the organisation has no issuance key, the HAIP Service falls back to its configured key (`Haip:IssuerSigningKey`, ES256 by default), or to an ephemeral P-256 key with a logged warning. The HAIP issuer metadata advertises only ES256. A classical ES256 co-key (`sorcha:haip-issuer-signing`) exists in the Wallet Service for post-quantum wallets, but nothing in the credential-signing path uses it yet; today it backs only the organisation's X.509 certificate. Aligning the issuance key, the certificate key and the advertised algorithm is part of SEC-016 (`specs/198-pqc-default-crypto/`).

**The honest framing:** post-quantum signatures protect the actions of participants who choose a post-quantum wallet. They do not yet cover dockets. At the HAIP wire boundary the cryptography is classical and that is what the standard demands. When HAIP profiles a post-quantum suite the platform will adopt it.

## Honest Gaps

Naming what is *not* implemented, with the same precision as what is:

- **Post-quantum is opt-in, and dockets are signed with ED25519** — see the table under [Post-Quantum Posture](#post-quantum-posture).
- **A register's crypto policy is not enforced per transaction.** The policy's accepted algorithms, required algorithms and enforcement mode are stored on the register and checked for consistency, but the Validator tests each signature against a fixed list of recognised algorithms (`ValidationEngine.ValidateCryptoPolicy`). Setting `requiredSignatureAlgorithms` to ML-DSA-65 does not currently cause an ED25519-only transaction to be refused.
- **SLH-DSA-192s is not on that fixed list.** Wallets can be created with it, but the Validator does not recognise the algorithm on a transaction. SLH-DSA-128s is recognised.
- **BBS+ Signatures** — IETF draft, the zero-knowledge predicate-proof mechanism for selective disclosure. Not implemented. Today's selective disclosure is *show or hide* (a recipient sees the field or doesn't), not *prove a predicate over a hidden field* (a recipient sees that age > 18 without seeing the age). The case for adding it is HAIP-aligned ZK proofs once the standards land.
- **mTLS at internal service hops** — the constitutional principle is in place. Wire enforcement is on the roadmap. Today, internal hops are JWT-authenticated but not mutually-TLS-authenticated. This is a defence-in-depth gap, not a cryptographic-evidence gap — the wallet signatures and docket signatures remain verifiable regardless of transport.
- **Register governance approvals prove custody, not organisational intent** — this is the sharpest gap on this list, and it is **not solved**. An organisation's governance key is its slot-100 (`sorcha:register-attestation`) key, derived from a wallet held in the platform's own custody. Any principal authorised to call the Wallet Service's signing endpoint for that wallet can therefore produce that organisation's approval signature. A sealed approval proves *the node was asked to use the organisation's key* — it does not prove the organisation decided anything. The exposure is worst under a `Unanimous` quorum, where a single sufficiently-privileged principal can satisfy an entire consortium. Feature 189 narrowed the surface without closing it: approvals are now produced outside the server's automatic path rather than manufactured by it (R-014), every counted approval must carry an accountability block naming a responsible individual (FR-029), and both signatures are re-verified independently on every node (FR-032). But the named individual's key is custodied the same way, so the accountability block records *who was named*, not who consented. Closing this needs the organisation's governance key held outside the platform — the open key-custody question in `specs/189-org-signed-governance/` (T083), tracked as issue #1380. Until then, treat a register's governance trail as an audit record of key use, not as non-repudiable organisational consent.
- **mdoc / ISO 18013-5** — implemented (`Sorcha.Mdoc`, Features 135 and 185): issuance and online OpenID4VP verification, plus proximity presentation over BLE with `deviceMac`/`COSE_Mac0` verified against the standard's own Annex D vectors. The remaining gap is **interoperability evidence**, not capability: the bar to date is Sorcha's own devices plus those reference vectors, not a certified third-party reader, and `MdocIssuer` still uses a flat namespace equal to the docType where a real mDL separates the two.
- **Encryption at rest has one fail-open, and promotion is not retrospective.** Both are now verified rather than assumed — see step 2b of the reviewer path below. (a) On a Normal register, if *no* disclosure recipient's public key resolves on that register, `ActionExecutionService` falls through to the plaintext transaction builder and writes field values in the clear, logging only `recipient skipped`. The register still reports `devMode: false`. Tracked as issue #1581; the conformance check's `P3.2` is the assertion that catches it. (b) Promoting a register from DevMode to Normal is one-way and *forward-only*: the ledger is immutable, so every payload sealed while it was in DevMode remains plaintext permanently. Promotion protects what a register stores next, not what it already holds.
- **DID method registration** — `did:sorcha:org:` and `did:sorcha:holder:` are implemented but not registered with the W3C DID method registry. Cross-platform DID resolution requires bilateral agreement; this is a network-effect gap, not a security one.
- **Recipient wallet addresses are always visible on the sealed envelope; `disclosureMetadata: minimal` is reserved, not implemented.** Every disclosure group's transaction carries `wrappedKeys[].walletAddress` in the clear, so any reader of the transaction — including a replica party to nothing — learns the full recipient set for an action, even for a group it cannot decrypt. `RegisterPolicy.DisclosureMetadata` names this as a governed per-register policy point (`public`/`minimal`), but only `public` — today's behaviour — is implemented; setting `minimal` is refused at policy-set time (`RegisterPolicyEndpoints.ValidateDisclosureMetadata`) rather than silently accepted with no effect. Implementing it needs recipient notification to move from server-side resolution (the inbox writers resolve a recipient's platform user from the wallet address today) to client-side scanning, tracked separately from issue #1684 L1.

## Security Audits and Review Cycle

The platform has been subject to two formal security reviews. The March 2026 static-analysis audit (`docs/security/SECURITY-AUDIT-2026-03-19.md`) identified seven CRITICAL/HIGH findings across consensus integrity, replay protection, and infrastructure configuration; the consensus vote-signature and replay-protection gaps were closed before that report was published. A June 2026 architecture review (internal, 2026-06-02) identified three further findings — reversibly-encoded TOTP secrets, unauthenticated system-wallet endpoints, and consumer tokens reaching blueprint authoring — all of which were remediated in the concurrent security-hardening cycle (Features 146/147/148). Infrastructure items from the March audit (Redis password, CORS restriction, default JWT signing key) remain open production-deployment prerequisites and are documented in the admin configuration reference. The Honest Gaps section above names what is intentionally deferred, not what was overlooked.

## The Trust Anchor Model

Cryptography is only as strong as its root keys. Sorcha's trust anchors are seeded by a *public genesis ceremony* — see spec 099 (System Register Genesis). The ceremony:

1. Generates the initial validator key set in public, with witnesses.
2. Imports those keys into the system register as the founding trust anchors.
3. Publishes the genesis docket with the witness signatures.
4. Locks the register so the genesis docket is the irrevocable cryptographic origin.

A production deployment cannot bypass this — running a Sorcha network without a published genesis ceremony means the validators are anonymous and the trust chain is rooted in nothing third-party-auditable.

The CLI tool that runs the ceremony is `src/Apps/Sorcha.Cli` (`sorcha network genesis`). The n1 deployment was bootstrapped through this ceremony in April 2026 and is the reference for how the process plays out in practice.

Subsequent trust anchors (new validators, new issuing authorities, new participating organisations) are added through register-recorded admission events, each signed by the existing quorum. The trust graph is itself a Sorcha workflow — the platform eats its own dog food.

## Authentication and Authorization

Inside the platform, authentication is OAuth 2.0 / JWT Bearer. The Tenant Service is the JWT issuer; every other service is a resource server that validates tokens against the issuer's public key set. Roles, scopes, and platform-org topology are propagated through JWT claims.

Internal service-to-service calls also use JWTs (with a service identity rather than a user identity) and a delegation token mechanism that propagates the original user's identity through service hops. See [`docs/guides/AUTHENTICATION-SETUP.md`](guides/AUTHENTICATION-SETUP.md) for the full configuration and [`docs/guides/JWT-CONFIGURATION.md`](guides/JWT-CONFIGURATION.md) for token lifetime and signing-key management.

Rate limiting is centralised through the ServiceDefaults `AddRateLimiting()` extension; per-policy limits are bound from `RateLimitSettings`. See `CLAUDE.md` § "Critical Patterns" for the conventions.

## What an Independent Reviewer Should Verify

If you are reviewing Sorcha's security claims and only have an hour, this is the path that produces the most signal:

1. Read the **genesis ceremony** for an actual deployment (n1 is the reference). Confirm the validator key set is publicly recorded and the witnesses are independent.
2. Pick one walkthrough run (`walkthroughs/TradeFinance/run.ps1`) and **verify a single docket independently** — pull it from the register, recompute the Merkle hash, verify the validator quorum signatures against the genesis-recorded keys.
2b. **Verify encryption at rest from storage, not from the API.** Run
   `walkthroughs/EncryptionAtRest/run-conformance.ps1`. It promotes one register from DevMode to
   Normal mid-run and requires the *same* MongoDB probe to **find** a known field value while the
   register is in DevMode and **fail to find it** afterwards — as raw text, base64, base64url, hex
   or UTF-16 — and additionally requires the decoded ciphertext to be opaque to the payload's own
   field *names*. The pairing is the point: an absence on its own is equally the result of a probe
   looking in the wrong place, so the check refuses to report the encrypted half unless the plaintext
   half demonstrably succeeded. Do **not** accept a check that reads the API's response body as
   evidence about storage — the API applies disclosure filtering, so it will hide a field it is
   storing in the clear.
3. Pick one credential issuance and **verify the SD-JWT VC end-to-end** — issuer signature, holder key binding, status list look-up, every disclosure decryption matches the schema.
4. Read [`STANDARDS.md`](../STANDARDS.md) and confirm every standard's `Components` cell points at code that actually implements that standard.
5. Read this document's **Honest Gaps** section and confirm the gaps are accurate — there is nothing claimed here that is not in the codebase, and there is nothing in the codebase that contradicts a claim here.

If any of those steps fails, the claim being made is wrong and we want to hear about it. Open an issue.

## Pointers

| Source | Purpose |
|---|---|
| [`STANDARDS.md`](../STANDARDS.md) | The standards-compliance source of truth |
| [`docs/architecture.md`](architecture.md) | How the platform produces the evidence this document discusses verifying |
| [`.specify/constitution.md`](../.specify/constitution.md) | Constitutional principles, including Security First |
| `specs/099-system-register-genesis/` | The genesis ceremony specification |
| `specs/079-trust-hardening/` | Trust hardening hardening for inter-tenant register interactions |
| `specs/113-storage-durability-audit/` | Storage durability and fail-fast model for production |
| `.claude/skills/cryptography/SKILL.md` | Implementation patterns for the cryptographic primitives |
