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
| T002 | Land the docs-correction patch with the HAIP co-key claim fixed (D17, #1799) | 🚧 |
| T003 | Align `design.md` with the decisions (D5 = A, D11, D16); this file | 🚧 |

## Phase 1 — safe groundwork

| ID | PR | Task | Status |
|---|---|---|---|
| T010 | 5 | #1581: failing test first. An empty or failed batch key lookup on an encrypted register must be refused, never written in plaintext. Every disclosed wallet must appear in the resolved set. If the test passes unchanged, retract the claim. | 📋 |
| T011 | 1 | `AlgorithmRegistry` in `Sorcha.Cryptography`: descriptors, aliases (legacy underscore names, `NIST-P256`, `RSA-4096`, `P-256`, `ES256`), purpose, status, sizes, fail-closed `Resolve`. **No caller changes.** | 📋 |
| T012 | 1 | Characterisation tests pinning what each existing list accepts and rejects today: `AlgorithmMapper`, `ValidationEngine` set, `TransactionValidator`, `CryptoPolicy.KnownAlgorithms`, `SignatureAlgorithmConverter`, the genesis file and the `wrappedKeys[].algorithm` spellings. | 📋 |
| T013 | 1b | Route the validator lists through the registry, with each acceptance delta listed. First confirm whether `TransactionValidator` runs inside `ConsensusEngine`. | 📋 |
| T014 | 2 | `Cryptography:DefaultSigningAlgorithm` / `DefaultEncryptionAlgorithm` settings with startup validation. Values stay at today's behaviour. | 📋 |
| T015 | 2 | Wallet `SignTransactionResponse.Algorithm` (additive, canonical name). Then remove client `?? "ED25519"` fallbacks, which now fail on absence. Each `Enum.TryParse<SignatureAlgorithm>(…) ? … : ED25519` fallback becomes a registry resolve that throws. Before making enum fields required on read, check that sealed payloads always carry them and that canonical bytes don't move. | 📋 |
| T016 | 3 | Remove BLS: Validator endpoints and models, `BLSThresholdProvider`, the `Nethermind.MclBindings` package, CLI `validator threshold`, Refit methods, UI panel and service, gateway route, docs. Add a 404 test. Name every deleted test. | 📋 |
| T017 | 3b | Remove dead `KeyManager`, `Transaction.SignAsync` and `RangeProofProvider` (D11). Disable the ZK inclusion endpoints by default and open an issue. | 📋 |
| T018 | 4 | `scripts/check-classical-defaults.ps1` + `.classical-crypto-boundary-allowlist`: a ratchet seeded from research Appendix A and the §7 boundary list, plus a CI workflow. Prove it catches a planted violation. | 📋 |
| T019 | 6 | NIST ACVP vectors for ML-DSA-65 (keyGen, sigGen, sigVer) and ML-KEM-768 (keyGen, encapDecap). Fetch from NIST's published repository, pin the commit, record provenance. Report the groups that ran and those skipped, and why. | 📋 |

## Phases 2–5

Tracked in `design.md` §8 (PRs 7–16). Each phase gets its own task block here when it starts.
