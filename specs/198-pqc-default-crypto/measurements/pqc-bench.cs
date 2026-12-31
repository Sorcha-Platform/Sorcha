#:project ../../../src/Common/Sorcha.Cryptography/Sorcha.Cryptography.csproj
#:property TargetFramework=net10.0
// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors
#pragma warning disable SYSLIB5006
// SEC-016 Phase 0 measurement harness. Measures the repo's own CryptoModule paths
// (what services actually call) plus BouncyCastle-direct for parameter sets the repo lacks.
using System.Diagnostics;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;

var cm = new CryptoModule();
var hash = SHA256.HashData("sorcha-sec016-bench"u8.ToArray());
var payloadKey = RandomNumberGenerator.GetBytes(32);
const int N = 500;

Console.WriteLine($"runtime {Environment.Version}  os {Environment.OSVersion}  cpus {Environment.ProcessorCount}");
Console.WriteLine($"N={N} iterations per op, median microseconds; sizes in bytes");
Console.WriteLine("| Algorithm (path) | pub | priv(stored) | sig/ct | keygen us | sign/wrap us | verify/unwrap us |");
Console.WriteLine("|---|---|---|---|---|---|---|");

foreach (var net in new[] { WalletNetworks.ED25519, WalletNetworks.NISTP256, WalletNetworks.RSA4096, WalletNetworks.ML_DSA_65, WalletNetworks.SLH_DSA_128s, WalletNetworks.SLH_DSA_192s })
{
    int n = net is WalletNetworks.RSA4096 or WalletNetworks.SLH_DSA_128s or WalletNetworks.SLH_DSA_192s ? 10 : N;
    var gr = await cm.GenerateKeySetAsync(net, RandomNumberGenerator.GetBytes(64));
    bool seeded = gr.IsSuccess && gr.Value.PublicKey.Key != null;
    if (!seeded) { Console.WriteLine($"  note: {net} seeded keygen -> {gr.Status} {gr.ErrorMessage}; using unseeded"); gr = await cm.GenerateKeySetAsync(net, null); }
    if (!gr.IsSuccess || gr.Value.PublicKey.Key == null) { Console.WriteLine($"| {net} | keygen FAILS {gr.Status} {gr.ErrorMessage} |"); continue; }
    var ks = gr.Value!;
    var kg = Median(n, () => cm.GenerateKeySetAsync(net, seeded ? RandomNumberGenerator.GetBytes(64) : null).GetAwaiter().GetResult());
    byte[] sig = null!;
    int ctr=0; var s = Median(n, () => sig = cm.SignAsync(SHA256.HashData(BitConverter.GetBytes(ctr++)), (byte)net, ks.PrivateKey.Key!).GetAwaiter().GetResult().Value!);
    sig = cm.SignAsync(hash, (byte)net, ks.PrivateKey.Key!).GetAwaiter().GetResult().Value!;
    var vstat = await cm.VerifyAsync(sig, hash, (byte)net, ks.PublicKey.Key!);
    var v = Median(n, () => cm.VerifyAsync(sig, hash, (byte)net, ks.PublicKey.Key!).GetAwaiter().GetResult());
    Console.WriteLine($"| {net} (CryptoModule sign, verify={vstat}) | {ks.PublicKey.Key!.Length} | {ks.PrivateKey.Key!.Length} | {sig.Length} | {kg} | {s} | {v} |");
}

// Key wrapping of a 32-byte payload key, via CryptoModule.EncryptAsync/DecryptAsync (the pipeline's path)
foreach (var net in new[] { WalletNetworks.ED25519, WalletNetworks.NISTP256, WalletNetworks.RSA4096, WalletNetworks.ML_KEM_768, WalletNetworks.ML_DSA_65 })
{
    int n = net == WalletNetworks.RSA4096 ? 20 : N;
    var gr2 = await cm.GenerateKeySetAsync(net, RandomNumberGenerator.GetBytes(64));
    if (!gr2.IsSuccess || gr2.Value.PublicKey.Key == null) gr2 = await cm.GenerateKeySetAsync(net, null);
    var ks = gr2.Value!;
    var enc = await cm.EncryptAsync(payloadKey, (byte)net, ks.PublicKey.Key!);
    if (!enc.IsSuccess) { Console.WriteLine($"| {net} wrap (CryptoModule) | {ks.PublicKey.Key!.Length} | {ks.PrivateKey.Key!.Length} | FAILS: {enc.Status} {enc.ErrorMessage} | | | |"); continue; }
    var ct = enc.Value!;
    var dec = await cm.DecryptAsync(ct, (byte)net, ks.PrivateKey.Key!);
    var ok = dec.IsSuccess && dec.Value!.AsSpan().SequenceEqual(payloadKey);
    var w = Median(n, () => cm.EncryptAsync(payloadKey, (byte)net, ks.PublicKey.Key!).GetAwaiter().GetResult());
    var u = Median(n, () => cm.DecryptAsync(ct, (byte)net, ks.PrivateKey.Key!).GetAwaiter().GetResult());
    Console.WriteLine($"| {net} wrap (CryptoModule, roundtrip={ok}) | {ks.PublicKey.Key!.Length} | {ks.PrivateKey.Key!.Length} | {ct.Length} | - | {w} | {u} |");
}

// BouncyCastle-direct: parameter sets the repo does not expose (Phase 4 candidates)
var rng = new SecureRandom();
foreach (var p in new[] { MLDsaParameters.ml_dsa_44, MLDsaParameters.ml_dsa_65, MLDsaParameters.ml_dsa_87 })
{
    var g = new MLDsaKeyPairGenerator(); g.Init(new MLDsaKeyGenerationParameters(rng, p));
    var kp = g.GenerateKeyPair();
    var pub = ((MLDsaPublicKeyParameters)kp.Public).GetEncoded();
    byte[] sig = null!;
    int c2=0; var s = Median(N, () => { var m = SHA256.HashData(BitConverter.GetBytes(c2++)); var sg = new MLDsaSigner(p, true); sg.Init(true, kp.Private); sg.BlockUpdate(m, 0, m.Length); sig = sg.GenerateSignature(); });
    { var sg = new MLDsaSigner(p, true); sg.Init(true, kp.Private); sg.BlockUpdate(hash, 0, hash.Length); sig = sg.GenerateSignature(); }
    var v = Median(N, () => { var sg = new MLDsaSigner(p, true); sg.Init(false, kp.Public); sg.BlockUpdate(hash, 0, hash.Length); sg.VerifySignature(sig); });
    var kg = Median(N, () => g.GenerateKeyPair());
    Console.WriteLine($"| {p.Name} (BC direct) | {pub.Length} | seed 32 | {sig.Length} | {kg} | {s} | {v} |");
}
foreach (var p in new[] { MLKemParameters.ml_kem_768, MLKemParameters.ml_kem_1024 })
{
    var g = new MLKemKeyPairGenerator(); g.Init(new MLKemKeyGenerationParameters(rng, p));
    var kp = g.GenerateKeyPair();
    var pub = ((MLKemPublicKeyParameters)kp.Public).GetEncoded();
    var encap = new MLKemEncapsulator(p); encap.Init(kp.Public);
    var ct = new byte[encap.EncapsulationLength]; var ss = new byte[encap.SecretLength];
    var e = Median(N, () => encap.Encapsulate(ct, 0, ct.Length, ss, 0, ss.Length));
    var decap = new MLKemDecapsulator(p); decap.Init(kp.Private);
    var d = Median(N, () => decap.Decapsulate(ct, 0, ct.Length, ss, 0, ss.Length));
    var kg = Median(N, () => g.GenerateKeyPair());
    Console.WriteLine($"| {p.Name} (BC direct, KEM ct only) | {pub.Length} | seed 64 | {ct.Length} | {kg} | {e} | {d} |");
}

// Platform API availability (.NET 10 System.Security.Cryptography.MLDsa / MLKem)
Console.WriteLine($"platform MLDsa.IsSupported={MLDsa.IsSupported} MLKem.IsSupported={MLKem.IsSupported} SlhDsa.IsSupported={SlhDsa.IsSupported}");

static long Median(int n, Action a)
{
    a(); a(); // warm-up
    var t = new double[n];
    for (int i = 0; i < n; i++) { var sw = Stopwatch.StartNew(); a(); t[i] = sw.Elapsed.TotalMicroseconds; }
    Array.Sort(t); return (long)t[n / 2];
}
