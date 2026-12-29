# Task: Enforce the per-register crypto policy in transaction validation

**ID:** SEC-018
**Status:** Not Started
**Priority:** High (P1)
**Estimate:** TBD (size after the design step)
**Assignee:** Unassigned
**Created:** 2026-12-29
**Updated:** 2026-12-29

## Context

A register's `CryptoPolicy` can be set at genesis and changed through governance, but transaction
validation does not read it. `ValidateCryptoPolicy` compares signatures with a hardcoded list. So a
register can govern an algorithm out and validators still accept it. That is the control we need if a
signature scheme weakens, and `docs/reference/development-status.md` lists it as delivered.

Findings are from reading master at `c5740cf`; nothing was run. **Confirm each one first.**

| # | Finding | Where |
|---|---------|-------|
| 1 | `ValidateCryptoPolicy` uses a hardcoded set. No accepted / required / deprecated / `EnforcementMode` / `EffectiveFrom` check was found in transaction validation. | `src/Services/Sorcha.Validator.Service/Services/ValidationEngine.cs` (~1066) |
| 2 | `ApplyCryptoPolicyUpdate` only logs and returns a description. | `src/Services/Sorcha.Validator.Service/Services/ControlDocketProcessor.cs` (~962) |
| 3 | SLH-DSA-192s is implemented and allowed by `TransactionValidator`, but missing from the engine's set, `KnownAlgorithms` and `CreateDefault()`. The engine should therefore reject it. | `ValidationEngine.cs`; `src/Common/Sorcha.Register.Models/CryptoPolicy.cs` |
| 4 | Lists disagree on names: `TransactionValidator` allows `NIST-P256` / `RSA-4096` but not the canonical `NISTP256` / `RSA4096` that `AlgorithmMapper` emits. | `src/Common/Sorcha.Validator.Core/Validators/TransactionValidator.cs` (~251) |
| 5 | The "policy rejects" tests compare sets built inside the test and never call the engine. | `tests/Sorcha.Validator.Service.Tests/Services/SlhDsaPolicyIntegrationTests.cs`, `CryptoPolicyValidationTests.cs` |
| 6 | `GetActivePolicyAsync` returns the permissive default on any exception. Reusing it as is would fail open. | `src/Services/Sorcha.Register.Service/Services/CryptoPolicyService.cs` (~87) |

**Related:** SEC-016 (this enforces whatever SEC-016 decides; it does not choose algorithms), spec
`specs/040-quantum-safe-crypto/`, #1775, #1777, #1215, #1786.

## Requirements

1. **One algorithm registry.** Validators and policy code resolve names through `AlgorithmMapper` (or
   one registry built on it). Compare canonical identifiers, so aliases cannot bypass or break a policy.
   Include SLH-DSA-192s.
2. **Enforce the register's policy.**
   - Strict: reject an algorithm that is not accepted, and a transaction missing a required one.
   - Permissive: accept, and log a warning.
   - Deprecated: accept with a warning, unless it is also no longer accepted.
   - An algorithm the platform does not support is always rejected.
3. **Deterministic across validators.** Choose the policy from ledger order, not wall-clock time at
   validation (see #1775). Define how `EffectiveFrom` fits that.
4. **History stays valid.** Transactions sealed under an earlier policy must still verify on replay,
   sync and audit.
5. **Trusted source.** Use only sealed, authorised policy updates. `IsCryptoPolicyUpdate` selects on
   a metadata label; check whether that label is signed (see #1777).
6. **Fail closed.** If the policy cannot be resolved, do not fall back to the permissive default. A
   register that genuinely has no policy still gets the default.
7. **No lock-out.** Genesis / Control exemptions still come only from `IExemptionAuthorityResolver`.
   State how a register recovers if its policy excludes its own governance signers' algorithms.

**Design first:** requirements 3, 4 and 7 are consensus-affecting. Write a spec under `specs/` and get
Stuart's agreement before changing validation.

**Out of scope:** new algorithms (including the NIST round-three candidates), changing defaults to
Strict, removing classical algorithms (SEC-016), and the HAIP / mdoc / passkey wire boundary.

**Check and report, do not fix here:** `ICryptoModule.HybridVerifyAsync` has no callers in `src`, and it
verifies with the `WitnessPublicKey` carried in the signature. Confirm how hybrid signatures are verified
today, and that any caller binds that key to the wallet address.

## Acceptance criteria

Tests must call the real `ValidationEngine`, not re-implement the rule.

- [ ] Strict policy without ED25519: an ED25519 transaction is rejected with a `VAL_POLICY_*` error.
- [ ] The same transaction under Permissive is accepted and logs a warning.
- [ ] Strict policy requiring ML-DSA-65: a transaction without it is rejected.
- [ ] A validly signed SLH-DSA-192s transaction passes when the policy accepts it.
- [ ] Every alias in `AlgorithmMapper` gives the same result as its canonical name.
- [ ] Retirement: accept ED25519, seal a policy update removing it, reject the next ED25519
      transaction, and still verify the earlier one on replay.
- [ ] Two validators reach the same decision for a transaction next to a policy change.
- [ ] A policy lookup failure does not admit a transaction.
- [ ] The set-only tests in finding 5 are replaced.
- [ ] Retirement is also proved on a running node, not only in tests.
- [ ] `MASTER-TASKS.md`, `docs/reference/development-status.md`, `docs/security-model.md` and
      `STANDARDS.md` match the shipped behaviour.

## Verify

```bash
dotnet test --project tests/Sorcha.Validator.Service.Tests/Sorcha.Validator.Service.Tests.csproj
dotnet test --project tests/Sorcha.Register.Service.Tests/Sorcha.Register.Service.Tests.csproj
dotnet test --project tests/Sorcha.Cryptography.Tests/Sorcha.Cryptography.Tests.csproj
```
