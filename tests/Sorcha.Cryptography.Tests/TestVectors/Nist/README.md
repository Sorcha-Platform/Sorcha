# NIST ACVP test vectors — ML-DSA-65 and ML-KEM-768

Vendored for SEC-016 T019. Read by the tests in `Unit/Pqc/Acvp/` (`MlDsa65AcvpTests`,
`MlKem768AcvpTests`, `AcvpCoverageReportTests`).

## Provenance

| | |
|---|---|
| Source | NIST Automated Cryptographic Validation Protocol server, <https://github.com/usnistgov/ACVP-Server> |
| Path | `gen-val/json-files/{set}/prompt.json` and `expectedResults.json` |
| Commit | `3adf0837732eab0f801b387692b2db2166687208` (`master`, committed 2026-12-21T18:34:51Z) |
| Retrieved | 2026-12-31, from `https://raw.githubusercontent.com/usnistgov/ACVP-Server/3adf0837732eab0f801b387692b2db2166687208/gen-val/json-files/{set}/{file}` |
| Licence | NIST-developed, not subject to copyright protection in the United States (public domain there), distributed under the NIST software notice in the repository's `README.md` (it has no `LICENSE` file). That notice is reproduced in full below, as it requires. |
| Modification notice | **Modified 2026-12-31 by Sorcha Contributors:** test groups for parameter sets other than ML-DSA-65 and ML-KEM-768 removed. Nothing else changed. Source: National Institute of Standards and Technology. |

Nothing was reconstructed or typed by hand. Each file is the upstream file with test groups removed.

SHA-256 of the **upstream, unfiltered** files at that commit:

| Set | `prompt.json` | `expectedResults.json` |
|---|---|---|
| ML-DSA-keyGen-FIPS204 | `e452891e6849605ece0dedaf0d4cd216cda283abd950d7503921e7b46a3f7953` | `2de20e48f07d0e3895b84197917f564504670f17c368a36eae1eed4bc20dbf85` |
| ML-DSA-sigGen-FIPS204 | `ac916a58f4db15d30684686deaec4426b8d713932f0389ff2728e93abd7f62d6` | `17bf0355c6e30c58bf2947d01c1018c0290cb675faf1801a480ab2887e435261` |
| ML-DSA-sigVer-FIPS204 | `c079f98addbde09bb8a577fa37683fa592a32e82ea116f1de21c91eda8c8c9bb` | `09404115e6ae01df4d7da39d26923f5e7d0f4f4aa8337968e06151ec322e4013` |
| ML-KEM-keyGen-FIPS203 | `41fba17a98bd1f1964b0aadc5ea0c719a25c2a147a953a8671e55a5008363fec` | `f88e02c023e01202529f4701fcfd81426ba6a074c0d2a64df044fbadf01e170f` |
| ML-KEM-encapDecap-FIPS203 | `ace9bd00814c71c9b1043438533c28c81f57b880d795ff1ab0d0b5a5edc2f29d` | `47709884b4d8b462f5fa7de8b5f88a06b9a774e223c55f32c004351c65fcf122` |

The upstream ML-KEM-encapDecap file carries `"isSample": true`; the other four carry `false`. The
values are still NIST-generated with their expected answers, which is what these tests need.

## How the files were filtered

Only the parameter sets Sorcha deploys are kept: **ML-DSA-65** and **ML-KEM-768**. For each set, the
`tgId`s whose `prompt.json` group has that `parameterSet` are kept, and the same `tgId`s are kept in
`expectedResults.json`. Every other field, every kept group and every kept test case is unchanged.
Kept groups:

| Set | Kept `tgId`s |
|---|---|
| ML-DSA-keyGen-FIPS204 | 2 |
| ML-DSA-sigGen-FIPS204 | 3, 4, 9, 10, 15, 16, 21, 22 |
| ML-DSA-sigVer-FIPS204 | 3, 4, 9, 10 |
| ML-KEM-keyGen-FIPS203 | 2 |
| ML-KEM-encapDecap-FIPS203 | 2, 5, 9, 10 |

The files were re-serialised with Python's `json.dump(obj, f, indent=2)`, with no trailing newline.
On the **unfiltered** upstream files that serialisation reproduces every byte (checked for all ten),
so the only difference from upstream is the removed groups. `.gitattributes` here marks the JSON
`-text` so checkout does not rewrite line endings. The filter, in full:

```python
import json, sys, os, io
src, dst = sys.argv[1], sys.argv[2]
keep = {'ML-DSA': 'ML-DSA-65', 'ML-KEM': 'ML-KEM-768'}
for d in sorted(os.listdir(src)):
    p = json.load(open(os.path.join(src, d, 'prompt.json')))
    ids = [g['tgId'] for g in p['testGroups'] if g['parameterSet'] == keep[p['algorithm']]]
    os.makedirs(os.path.join(dst, d), exist_ok=True)
    for f in ('prompt.json', 'expectedResults.json'):
        j = json.load(open(os.path.join(src, d, f)))
        j['testGroups'] = [g for g in j['testGroups'] if g['tgId'] in ids]
        with io.open(os.path.join(dst, d, f), 'w', newline='\n', encoding='utf-8') as o:
            json.dump(j, o, indent=2)
```

`internalProjection.json` is not vendored. It was read at the same commit only to label cases in
this README (the `reason` column below); no test depends on it.

## What is tested, and at which layer

The classifier is `AcvpClassifier` (`Unit/Pqc/Acvp/AcvpDisposition.cs`). Every theory selects its
cases through it, and `AcvpCoverageReportTests` walks every case in every file through it, prints
this table to the test output, and pins the counts.

- **Wrapper**: Sorcha's `PqcSignatureProvider` / `PqcEncapsulationProvider`.
- **Primitive**: the BouncyCastle 2.7.0 call the wrapper makes, used where the wrapper cannot express
  the case. **This tests BouncyCastle, not Sorcha.**

Why keyGen cannot go through the wrapper: `GenerateMlDsa65KeyPair(byte[])` and
`GenerateMlKem768KeyPair(byte[])` HKDF-expand their input (`PqcSeedDerivation.Expand`) before
`FromSeed`, so no wrapper input yields the ACVP seed. The `FromSeed` call after that step is what's tested.

| Set | tgId | Group | Cases | Disposition |
|---|---|---|---|---|
| ML-DSA keyGen | 2 | AFT | 25 (tcId 26–50) | **Primitive**: `FromSeed` → pk, sk exact. Then **wrapper** `SignMlDsa65` / `VerifyMlDsa65` round trip (and a tampered-message reject) on each resulting key pair |
| ML-DSA sigGen | 3 | deterministic, external, pure | 15 | **Wrapper** 1 (tcId 45, the only empty context): exact signature, and `VerifyMlDsa65` accepts that signature under the pk BouncyCastle derives from the vector sk and rejects it with one bit flipped. **Primitive** 14 (31–44, non-empty context): `MLDsaSigner(deterministic)` + `ParametersWithContext`, exact signature |
| ML-DSA sigGen | 4 | deterministic, external, preHash | 15 | Skipped: wrapper has no HashML-DSA entry point |
| ML-DSA sigGen | 9, 10 | deterministic, internal (externalMu true / false) | 15 + 15 | Skipped: wrapper exposes only the external interface |
| ML-DSA sigGen | 15, 16 | hedged, external (pure / preHash) | 15 + 15 | Skipped: wrapper signs deterministically only |
| ML-DSA sigGen | 21, 22 | hedged, internal | 15 + 15 | Skipped: hedged (also internal) |
| ML-DSA sigVer | 3 | external, pure | 15 | **Wrapper** 1 (tcId 40, the only empty context; expected *reject*, reason "modified signature - hint"). **Primitive** 14 (31–39, 41–45) with `ParametersWithContext`: 3 accept (32, 43, 44), 11 reject |
| ML-DSA sigVer | 4 | external, preHash | 15 | Skipped: no HashML-DSA entry point |
| ML-DSA sigVer | 9, 10 | internal | 15 + 15 | Skipped: external interface only |
| ML-KEM keyGen | 2 | AFT | 25 (26–50) | **Primitive**: `FromSeed(d‖z)` → ek, dk exact; plus wrapper `CalculateMlKem768PublicKey(dk)` = ek |
| ML-KEM encapDecap | 2 | encapsulation | 25 (26–50) | **Primitive**: `MLKemEncapsulator` with a `SecureRandom` that yields exactly `m` (and throws if asked for more): c and k exact. The wrapper's `Encapsulate` takes no randomness, so it cannot run these |
| ML-KEM encapDecap | 5 | decapsulation | 10 (86–95) | **Wrapper** `Decapsulate`: k exact. Includes the 5 implicit-rejection cases (87, 90, 91, 93, 95, reason "modified ciphertext"), where k must be the rejection key |
| ML-KEM encapDecap | 9 | decapsulationKeyCheck | 10 (126–135) | **Wrapper** `Decapsulate` must fail for exactly the 5 keys ACVP rejects (126, 128, 129, 130, 134, "modified H") |
| ML-KEM encapDecap | 10 | encapsulationKeyCheck | 10 (136–145) | **Wrapper** `Encapsulate` must fail for exactly the 5 keys ACVP rejects (136, 137, 138, 140, 141, "noisy linear system values too large") |

Totals: **wrapper 32** tcIds (ML-DSA sigGen 1, sigVer 1, ML-KEM 30), plus ML-DSA keyGen 25 also driven
through the wrapper's sign/verify; **primitive 103** (ML-DSA keyGen 25, sigGen 14, sigVer 14;
ML-KEM keyGen 25, encapsulation 25); **skipped 150** (ML-DSA sigGen 105, sigVer 45).

**What the wrapper's ML-DSA coverage means.** For sigGen and sigVer the wrapper meets one ACVP
vector each, because only one case per file has an empty context. The wrapper's verifier is checked
against NIST known answers in both directions: it accepts the sigGen tcId 45 signature (under the pk
derived from its sk) and rejects that signature with one bit flipped, and it rejects sigVer tcId 40
("modified signature - hint"). `AcvpCoverageReportTests` pins that at accept 1, reject 1. The 25 keyGen
round trips add further wrapper sign/verify evidence, though they are not known-answer signatures. The
14 + 14 primitive cases prove the same `MLDsaSigner` the wrapper builds, with a context the wrapper
never passes.

Run: `dotnet test --project tests/Sorcha.Cryptography.Tests/Sorcha.Cryptography.Tests.csproj --filter-class "*Acvp*"`.

## NIST software notice (reproduced from the ACVP-Server README at the pinned commit)

> NIST-developed software is provided by NIST as a public service. You may use, copy, and distribute copies of the software in any medium, provided that you keep intact this entire notice. You may improve, modify, and create derivative works of the software or any portion of the software, and you may copy and distribute such modifications or works. Modified works should carry a notice stating that you changed the software and should note the date and nature of any such change. Please explicitly acknowledge the National Institute of Standards and Technology as the source of the software. 
>
> NIST-developed software is expressly provided "AS IS." NIST MAKES NO WARRANTY OF ANY KIND, EXPRESS, IMPLIED, IN FACT, OR ARISING BY OPERATION OF LAW, INCLUDING, WITHOUT LIMITATION, THE IMPLIED WARRANTY OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE, NON-INFRINGEMENT, AND DATA ACCURACY. NIST NEITHER REPRESENTS NOR WARRANTS THAT THE OPERATION OF THE SOFTWARE WILL BE UNINTERRUPTED OR ERROR-FREE, OR THAT ANY DEFECTS WILL BE CORRECTED. NIST DOES NOT WARRANT OR MAKE ANY REPRESENTATIONS REGARDING THE USE OF THE SOFTWARE OR THE RESULTS THEREOF, INCLUDING BUT NOT LIMITED TO THE CORRECTNESS, ACCURACY, RELIABILITY, OR USEFULNESS OF THE SOFTWARE.
>
> You are solely responsible for determining the appropriateness of using and distributing the software and you assume all risks associated with its use, including but not limited to the risks and costs of program errors, compliance with applicable laws, damage to or loss of data, programs or equipment, and the unavailability or interruption of operation. This software is not intended to be used in any situation where a failure could cause risk of injury or damage to property. The software developed by NIST employees is not subject to copyright protection within the United States.
