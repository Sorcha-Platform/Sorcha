#!/usr/bin/env pwsh
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Sorcha Contributors
#
# CLASSICAL-DEFAULTS RATCHET (SEC-016, specs/198-pqc-default-crypto, task T018).
#
# SEC-016 moves Sorcha's defaults for NEW keys, signatures and key wrapping to post-quantum algorithms
# (ML-DSA-65 / ML-KEM-768). Classical algorithms (Ed25519, P-256, RSA, X25519 sealed box) are allowed
# only at a named external boundary (research.md section 7, B1-B11) or as legacy verify/decrypt (B11).
# This gate stops a classical algorithm being re-introduced as a default or for a new key.
#
# TWO FILES, TWO MEANINGS
#
#   .classical-crypto-boundary-allowlist   PERMANENT POLICY, not a ratchet. `path|boundary-id|reason`,
#                                          boundary-id in B1..B11. A listed file is exempt entirely.
#   .classical-defaults-allowlist          RATCHET, may only shrink. `path|count` = number of matching
#                                          LINES in that file. A count that goes UP fails (regression);
#                                          a count that goes DOWN without updating the file also fails
#                                          (stale - a count left too high buys back room for a regression).
#
# WHAT IS DETECTED (src/**/*.cs and *.razor; obj, bin, tests, comments skipped)
#
#   P1 string-literal default. `= "ED25519"`, `?? "ED25519"`, default parameters, property initialisers,
#      and named arguments `algorithm: "ED25519"` - for ED25519, NISTP256, NIST-P256, P-256, RSA4096,
#      RSA-4096, ES256 (case-insensitive). WHY: a literal that supplies the value when the caller gave
#      none IS the default. Comparisons (`==`, `!=`), switch arms (`=>`) and `case "X":` are NOT matched:
#      those are verification / parsing maps, which are allowed everywhere.
#   P2 enum default. `= WalletNetworks.ED25519`, `?? SignatureAlgorithm.ED25519` etc. (assignments,
#      initialisers, null-coalescing, ternary branches), plus `default(WalletNetworks)` and
#      `(WalletNetworks)0`. WHY: the enum is how most call sites pick the algorithm of a new key; the
#      zero value is Ed25519, so an uninitialised field or `default` silently selects it. `=>` arms
#      (`"ED25519" => WalletNetworks.ED25519`) and `==` are NOT matched.
#   P3 new classical encryption call. EncryptED25519Async, EncryptNISTP256Async, EncryptRSA4096Async,
#      SealedPublicKeyBox.Create, ConvertEd25519PublicKeyToCurve25519PublicKey. WHY: these wrap a key for
#      a NEW recipient with a classical KEM; anywhere outside the boundary it must be the hybrid/ML-KEM
#      path. (The Decrypt* counterparts are legacy-read and deliberately not matched.)
#
# NOT COUNTED (by construction or by exempt path): the registry itself (AlgorithmRegistry.cs,
# AlgorithmDescriptor.cs, AlgorithmMapper.cs) and WalletNetworks.cs, JWK builders, display colour maps.
#
# KNOWN SCOPE LIMIT: only .cs and .razor under src/. PowerShell walkthroughs, demos, JSON and SQL/EF
# defaults (e.g. a DB column default) are not scanned; they are tracked in research Appendix A.
#
# Usage:
#   pwsh scripts/check-classical-defaults.ps1            # gate
#   pwsh scripts/check-classical-defaults.ps1 -Report    # print current counts (to seed/update)
#   pwsh scripts/check-classical-defaults.ps1 -SelfTest  # plant violations in a temp tree, assert exit 1
#
# Exit codes: 0 held; 1 new/increased use, stale entry, malformed list, or extraction floor breach.

[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path "$PSScriptRoot/..").Path,
    [switch]$Report,
    [switch]$SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Non-vacuity floor: a broken scanner must FAIL, not read as a clean gate.
$MinTotalScanned = 20

$algos = 'ED25519|NISTP256|NIST-P256|P-256|RSA4096|RSA-4096|ES256'
$enums = 'WalletNetworks|SignatureAlgorithm'
$enumMembers = 'ED25519|NISTP256|RSA4096'

$patterns = @(
    # P1: `= "X"` (not ==, !=, <=, >=, =>) or `?? "X"` or named argument `...algorithm: "X"` or EF `defaultValue: "X"`
    "(?<![=!<>])=(?![=>])\s*""(?:$algos)"""
    "\?\?\s*""(?:$algos)"""
    "\b(?:\w*[Aa]lgorithm|defaultValue)\s*:\s*""(?:$algos)"""
    # P1b: lambda / discard-arm default (`DefaultValueFactory = _ => "X"`, `_ => "X"`), EF `HasDefaultValue("X")`
    "(?:\b_|\(\s*\))\s*=>\s*""(?:$algos)"""
    "\bHasDefaultValue\(\s*""(?:$algos)"""
    # P1c: bare literal as a call argument (`CreateAsync(name, "ED25519", owner)`), minus comparison /
    # list-building contexts that only NAME the algorithm (see $argNoise).
    "[(,]\s*""(?:$algos)""\s*[,)]"
    # P1d: literal alone on its line = a multi-line call argument (`CreateWalletAsync(\n name,\n "ED25519",`)
    "^\s*""(?:$algos)""\s*,?\s*$"
    # P2: enum member as value of an assignment / initialiser / coalesce / ternary branch
    "(?:(?<![=!<>])=(?![=>])|\?\?|\?|:)\s*(?:\w+\.)*(?:$enums)\.(?:$enumMembers)\b(?!\s*=>)"
    "default\(\s*WalletNetworks\s*\)"
    "\(\s*WalletNetworks\s*\)\s*0\b"
    # P3: new classical encryption
    "\b(?:EncryptED25519Async|EncryptNISTP256Async|EncryptRSA4096Async)\b"
    "\bSealedPublicKeyBox\.Create\b"
    "\bConvertEd25519PublicKeyToCurve25519PublicKey\b"
    # P4: validator that accepts ONLY classical algorithm names (`[RegularExpression("^(ED25519|P-256|RSA-4096)$")]`),
    # which makes a PQC algorithm unrepresentable at that API (e.g. InitiateWalletLinkRequest).
    "RegularExpression\(\s*""[^""]*\b(?:$algos)\b"
)
$regexes = $patterns | ForEach-Object { [regex]::new($_, 'IgnoreCase') }
# Lines where a bare literal argument only compares / lists / documents an algorithm, not defaults it.
# Applied to P1c lines only (a line that matches another pattern is still counted).
$argNoise = [regex]::new('\b(?:Equals|Contains|StartsWith|EndsWith|IsMatch|Compare\w*|ContainsKey|TryGetValue|Remove|Split|Replace|HasComment|Description|Describe|WithDescription|WithSummary|Assert\w*|Should|Is\w+)\s*\(|new\s*(?:string)?\[\]|HashSet|StringComparer|\bcase\b|InlineData|Theory|Fact', 'IgnoreCase')
$argIndex = 5   # index of the P1c pattern above

# Files that ARE the registry / enum definition: never counted.
$alwaysExempt = @('AlgorithmRegistry.cs', 'AlgorithmDescriptor.cs', 'AlgorithmMapper.cs', 'WalletNetworks.cs')

function Get-Rel([string]$repo, [string]$full) {
    $f = $full.Replace('\', '/'); $r = $repo.Replace('\', '/').TrimEnd('/')
    return $f.Substring($r.Length).TrimStart('/')
}

function Remove-Comments([string]$text, [bool]$razor) {
    $t = [regex]::Replace($text, '(?s)/\*.*?\*/', { param($m) ([regex]::Matches($m.Value, "`n") | ForEach-Object { "`n" }) -join '' })
    if ($razor) {
        $t = [regex]::Replace($t, '(?s)@\*.*?\*@', { param($m) ([regex]::Matches($m.Value, "`n") | ForEach-Object { "`n" }) -join '' })
        $t = [regex]::Replace($t, '(?s)<!--.*?-->', { param($m) ([regex]::Matches($m.Value, "`n") | ForEach-Object { "`n" }) -join '' })
    }
    $out = foreach ($line in ($t -split "`n")) {
        if ($line -match '^\s*//') { ''; continue }
        # Trailing // comment, only when an even number of quotes precede it (not inside a string).
        $idx = 0; $res = $line
        while (($idx = $res.IndexOf('//', $idx)) -ge 0) {
            $before = $res.Substring(0, $idx)
            if ((@($before.ToCharArray() | Where-Object { $_ -eq [char]34 }).Count % 2) -eq 0 -and ($idx -eq 0 -or $before[-1] -ne ':')) {
                $res = $before; break
            }
            $idx += 2
        }
        $res
    }
    return ($out -join "`n")
}

function Get-Counts([string]$repo, [hashtable]$boundary) {
    $counts = @{}
    $srcRoot = Join-Path $repo 'src'
    $files = Get-ChildItem -Path $srcRoot -Recurse -Include '*.cs', '*.razor' -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.FullName -notmatch '[\\/](obj|bin)[\\/]' -and
            $_.FullName -notmatch '[\\/][^\\/]*Tests?[\\/]' -and
            $_.Name -notmatch 'Tests?\.cs$' -and
            $alwaysExempt -notcontains $_.Name
        } | Sort-Object FullName
    foreach ($f in $files) {
        $rel = Get-Rel $repo $f.FullName
        if ($boundary.ContainsKey($rel)) { continue }
        $text = Get-Content -LiteralPath $f.FullName -Raw
        if ([string]::IsNullOrEmpty($text)) { continue }
        $clean = Remove-Comments $text ($f.Extension -eq '.razor')
        $n = 0
        foreach ($line in ($clean -split "`n")) {
            for ($i = 0; $i -lt $regexes.Count; $i++) {
                if (-not $regexes[$i].IsMatch($line)) { continue }
                if ($i -eq $argIndex -and $argNoise.IsMatch($line)) { continue }
                $n++; break
            }
        }
        if ($n -gt 0) { $counts[$rel] = $n }
    }
    return $counts
}

function Read-Boundary([string]$path) {
    $b = @{}
    if (-not (Test-Path -LiteralPath $path)) { return $b }
    foreach ($line in (Get-Content -LiteralPath $path)) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -eq 0 -or $trimmed.StartsWith('#')) { continue }
        $parts = $trimmed -split '\|', 3
        if ($parts.Count -ne 3 -or $parts[1].Trim() -notmatch '^B(?:[1-9]|1[01])$' -or $parts[2].Trim().Length -eq 0) {
            Write-Host "FAIL: malformed boundary line (expected 'path|B1..B11|reason'): $trimmed" -ForegroundColor Red
            exit 1
        }
        $b[$parts[0].Trim()] = $parts[1].Trim()
    }
    return $b
}

function Invoke-Gate([string]$repo, [bool]$report, [int]$floor) {
    $boundary = Read-Boundary (Join-Path $repo '.classical-crypto-boundary-allowlist')
    $counts = Get-Counts $repo $boundary
    $total = ($counts.Values | Measure-Object -Sum).Sum
    if ($null -eq $total) { $total = 0 }

    if ($report) {
        Write-Host "Current classical-default counts ($total across $($counts.Count) file(s)):" -ForegroundColor Cyan
        foreach ($k in ($counts.Keys | Sort-Object)) { Write-Host ("{0}|{1}" -f $k, $counts[$k]) }
        return 0
    }
    if ($total -lt $floor) {
        Write-Host "FAIL: only $total classical-default line(s) found (floor $floor)." -ForegroundColor Red
        Write-Host "Either the scanner has stopped working - and reads as a pass - or the real count has" -ForegroundColor Red
        Write-Host "genuinely fallen this far and the floor should be lowered deliberately in the same PR." -ForegroundColor Red
        return 1
    }

    $allowed = @{}
    $alPath = Join-Path $repo '.classical-defaults-allowlist'
    if (Test-Path -LiteralPath $alPath) {
        foreach ($line in (Get-Content -LiteralPath $alPath)) {
            $trimmed = ($line -split '#')[0].Trim()
            if ($trimmed.Length -eq 0) { continue }
            $parts = $trimmed -split '\|'
            if ($parts.Count -ne 2) {
                Write-Host "FAIL: malformed allowlist line (expected '<path>|<count>'): $trimmed" -ForegroundColor Red
                return 1
            }
            $allowed[$parts[0].Trim()] = [int]$parts[1].Trim()
        }
    }
    else { Write-Host "WARN: allowlist not found at $alPath - treating as empty." -ForegroundColor Yellow }

    $newFiles = @(); $increased = @(); $stale = @()
    foreach ($k in ($counts.Keys | Sort-Object)) {
        if (-not $allowed.ContainsKey($k)) { $newFiles += "$k|$($counts[$k])"; continue }
        if ($counts[$k] -gt $allowed[$k]) { $increased += "$k : allowlisted $($allowed[$k]), found $($counts[$k])" }
        elseif ($counts[$k] -lt $allowed[$k]) { $stale += "$k : allowlisted $($allowed[$k]), found $($counts[$k]) - lower it to $($counts[$k])" }
    }
    foreach ($k in ($allowed.Keys | Sort-Object)) {
        if (-not $counts.ContainsKey($k)) { $stale += "$k : allowlisted $($allowed[$k]), found 0 - remove this line" }
    }

    $failed = $false
    if ($newFiles.Count -gt 0 -or $increased.Count -gt 0) {
        $failed = $true
        Write-Host ""
        Write-Host "FAIL: classical algorithm introduced as a default or for a new key (SEC-016)." -ForegroundColor Red
        foreach ($n in $newFiles) { Write-Host "  NEW FILE       $n" -ForegroundColor Yellow }
        foreach ($i in $increased) { Write-Host "  INCREASED      $i" -ForegroundColor Yellow }
        Write-Host ""
        Write-Host "Take the algorithm from the registry/settings default (ML-DSA-65 / ML-KEM-768), not a literal."
        Write-Host "If this file is a genuine external boundary (research.md section 7), add it to"
        Write-Host ".classical-crypto-boundary-allowlist as 'path|B<n>|reason' - that is a policy decision, not a ratchet bump."
    }
    if ($stale.Count -gt 0) {
        $failed = $true
        Write-Host ""
        Write-Host "FAIL: stale allowlist entries - these files now have FEWER than allowlisted:" -ForegroundColor Red
        foreach ($s in $stale) { Write-Host "  - $s" -ForegroundColor Yellow }
        Write-Host ""
        Write-Host "Tighten .classical-defaults-allowlist in the same PR. It may only shrink."
    }
    if ($failed) { return 1 }

    Write-Host ("OK: classical-defaults ratchet held. {0} line(s) across {1} file(s), all at their allowlisted counts; {2} boundary file(s) exempt." -f $total, $counts.Count, $boundary.Count) -ForegroundColor Green
    return 0
}

if ($SelfTest) {
    # Copy gate inputs to a temp tree, plant violations, and require exit 1 each time (and 0 when clean).
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("classical-selftest-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path "$tmp/src/Svc" -Force | Out-Null
    try {
        # Seed with 3 distinct violating lines so the floor can be set to 1 for the test.
        Set-Content "$tmp/src/Svc/Existing.cs" @'
public class A { public string Algorithm { get; set; } = "ED25519"; }
public class B { void M(string algorithm = "NISTP256") { } }
public class C { string F(string? x) => x ?? "RSA-4096"; }
'@
        Set-Content "$tmp/src/Svc/Clean.cs" @'
public class D {
  // = "ED25519" in a comment is ignored
  WalletNetworks Map(string s) => s switch { "ED25519" => WalletNetworks.ED25519, _ => throw null };
  bool Is(string s) => s == "ED25519";
}
'@
        Set-Content "$tmp/.classical-defaults-allowlist" "src/Svc/Existing.cs|3"
        $fail = 0
        function Assert-Exit([string]$name, [int]$want) {
            $got = Invoke-Gate $tmp $false 1
            if ($got -ne $want) { Write-Host "SELFTEST FAIL [$name]: expected exit $want, got $got" -ForegroundColor Red; $script:fail++ }
            else { Write-Host "SELFTEST ok   [$name]: exit $got" -ForegroundColor Green }
        }
        Assert-Exit 'baseline (mapping/comment/compare code not flagged)' 0
        $cases = [ordered]@{
            'planted default parameter'   = 'class X { void M(string algorithm = "ED25519") { } }'
            'planted ?? default'          = 'class X { string M(string? a) => a ?? "P-256"; }'
            'planted enum initialiser'    = 'class X { WalletNetworks N = WalletNetworks.ED25519; }'
            'planted default(WalletNetworks)' = 'class X { WalletNetworks N = default(WalletNetworks); }'
            'planted classical encrypt'   = 'class X { async Task M() => await svc.EncryptED25519Async(k, d); }'
            'planted sealed box'          = 'class X { void M() { SealedPublicKeyBox.Create(k, d); } }'
        }
        foreach ($c in $cases.Keys) {
            Set-Content "$tmp/src/Svc/Planted.cs" $cases[$c]
            Assert-Exit $c 1
            Remove-Item -Force "$tmp/src/Svc/Planted.cs"
        }
        # A boundary-listed file is exempt.
        Set-Content "$tmp/src/Svc/Planted.cs" 'class X { void M(string algorithm = "ES256") { } }'
        Set-Content "$tmp/.classical-crypto-boundary-allowlist" "src/Svc/Planted.cs|B1|test"
        Assert-Exit 'boundary-exempt file' 0
        Remove-Item -Force "$tmp/.classical-crypto-boundary-allowlist", "$tmp/src/Svc/Planted.cs"
        # Ratchet shrink without allowlist update must fail (stale).
        Set-Content "$tmp/src/Svc/Existing.cs" 'public class A { public string Algorithm { get; set; } = "ED25519"; }'
        Assert-Exit 'stale (count went down, allowlist not updated)' 1
        if ($fail -gt 0) { Write-Host "SELFTEST FAILED ($fail)" -ForegroundColor Red; exit 1 }
        Write-Host "SELFTEST PASSED" -ForegroundColor Green
        exit 0
    }
    finally { Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue }
}

exit (Invoke-Gate $RepoRoot ([bool]$Report) $MinTotalScanned)
