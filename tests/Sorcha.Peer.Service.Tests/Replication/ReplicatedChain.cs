// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Models;
using Sorcha.Cryptography.Utilities;
using Sorcha.Peer.Service.Models;
using Sorcha.Peer.Service.Replication;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Enums;
using Sorcha.ServiceClients.Register;
using Sorcha.Wallet.Contracts.Constants;
using Xunit;

namespace Sorcha.Peer.Service.Tests.Replication;

/// <summary>
/// A replicated chain as an HONEST proposer seals it, delivered through the Peer's real cache, with a local-Register
/// double that stores exactly what the Peer writes and serves it back (dockets, transactions, governance history).
/// Real <see cref="CryptoModule"/>, real hasher and Merkle tree, real <see cref="DocketFinalizationService"/>.
/// SEC-016 PR 11b review: the Peer now checks real content, so its tests must build real content.
/// </summary>
public sealed class ReplicatedChain
{
    private static readonly JsonSerializerOptions RelaxedPayload = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly CryptoModule _crypto = new();
    private readonly DocketHasher _hasher = new(new HashProvider());
    private readonly MerkleTree _merkle = new(new HashProvider());
    private readonly LocalRegister _register = new();
    private readonly string _registerId;
    private RegisterCache _cache = NewCache();
    private DocketFinalizationService _service;

    public ReplicatedChain(string? registerId = null)
    {
        _registerId = registerId ?? "reg-" + Guid.NewGuid().ToString("N")[..8];
        _service = NewService();
    }

    public string RegisterId => _registerId;
    public RegisterCache Cache => _cache;
    public DocketFinalizationService Service => _service;
    public LocalRegister Register => _register;


    public static RegisterCache NewCache() => new(new Mock<ILogger<RegisterCache>>().Object);

    public DocketFinalizationService NewService()
    {
        var services = new ServiceCollection();
        services.AddScoped<IRegisterServiceClient>(_ => _register.Client.Object);
        return new DocketFinalizationService(
            new Mock<ILogger<DocketFinalizationService>>().Object,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ValidatorKeyCache(new Mock<ILogger<ValidatorKeyCache>>().Object),
            _cache, _crypto, _hasher);
    }

    /// <summary>A Peer restart: fresh caches and service, the same local Register.</summary>
    public void Restart()
    {
        _cache = NewCache();
        _service = NewService();
    }

    public sealed record Keys(KeySet Set, WalletNetworks Network = WalletNetworks.ED25519)
    {
        public byte[] Public => Set.PublicKey.Key!;
        public byte[] Private => Set.PrivateKey.Key!;
    }

    public async Task<Keys> KeysAsync(WalletNetworks network = WalletNetworks.ED25519) => new((await _crypto.GenerateKeySetAsync(network)).Value!, network);

    public static ValidatorRosterEntry Signer(Keys keys, string context = SorchaDerivationPaths.DocketSigning) => new()
    {
        ValidatorId = "ws1-" + Convert.ToHexString(keys.Public)[..8],
        PublicKey = Convert.ToBase64String(keys.Public),
        Algorithm = SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>(AlgorithmMapper.ToAlgorithmName(keys.Network)),
        DerivationContext = context,
        Status = ValidatorKeyStatus.Active,
        AuthorizedAt = DateTimeOffset.UtcNow,
    };

    public static RegisterControlRecord Roster(params ValidatorRosterEntry[] entries) => new()
    {
        RegisterId = "0123456789abcdef0123456789abcdef",
        Name = "r",
        CreatedAt = DateTimeOffset.UtcNow,
        Validators = new ValidatorRoster { Validators = [.. entries], Version = entries.Length },
    };

    /// <summary>A control transaction in the wire shape (canonical JSON, base64url payload, real payload hash).</summary>
    public static TransactionModel ControlTx(
        RegisterControlRecord record, string? txId = null, string? payloadHash = null, DateTime? timeStamp = null)
    {
        var json = JsonSerializer.Serialize(new ControlTransactionPayload { Version = 1, Roster = record },
            RegisterSerializationOptions.Canonical);
        var element = JsonSerializer.Deserialize<JsonElement>(json);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(element, RelaxedPayload))));
        return new TransactionModel
        {
            TxId = txId ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            TimeStamp = timeStamp ?? DateTime.UtcNow,
            MetaData = new TransactionMetaData { TransactionType = TransactionType.Control },
            PayloadCount = 1,
            Payloads = [new PayloadModel { Data = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json)), Hash = payloadHash ?? hash }],
        };
    }

    public CachedTransaction Cached(TransactionModel tx) => new()
    {
        TransactionId = tx.TxId,
        RegisterId = _registerId,
        Data = JsonSerializer.SerializeToUtf8Bytes(tx, RegisterSerializationOptions.Canonical),
    };

    /// <summary>Replicates docket 0 carrying a roster of <paramref name="signers"/>, signed by the first.</summary>
    public Task SealGenesisAsync(params Keys[] signers) =>
        SealGenesisWithRosterAsync(signers[0], Roster(signers.Select(k => Signer(k)).ToArray()));

    public async Task SealGenesisWithRosterAsync(Keys proposer, RegisterControlRecord roster)
    {
        var genesis = await DocketAsync(0, proposer, transactions: [ControlTx(roster)], previousHash: null);
        var record = await _service.FinalizeAsync(_registerId, genesis);
        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
    }

    /// <summary>
    /// A docket as an honest proposer seals it: real Merkle root over its transactions, real hash, a ledger-shaped
    /// signature by <paramref name="proposer"/>. Cached (docket and transactions) as the relay delivers it.
    /// </summary>
    public async Task<CachedDocket> DocketAsync(
        long number,
        Keys proposer,
        IReadOnlyList<TransactionModel>? transactions = null,
        string? previousHash = "",
        bool stripSignature = false,
        bool omitMerkleRoot = false,
        bool omitCreatedAt = false,
        bool legacyShape = false,
        bool seal = true,
        bool tamperSignature = false)
    {
        transactions ??= [];
        if (previousHash == "")
            previousHash = _register.Dockets.TryGetValue(number - 1, out var prior) ? prior.DocketHash : new string('9', 64);

        var createdAt = new DateTimeOffset(2026, 12, 1, 10, 0, (int)(number % 60), TimeSpan.Zero);
        var merkleRoot = _merkle.ComputeMerkleRoot(transactions
            .Select(t => _hasher.ComputeTransactionHash(t.TxId, t.Payloads[0].Hash, new DateTimeOffset(t.TimeStamp, TimeSpan.Zero)))
            .ToList());
        var hash = _hasher.ComputeDocketHash(_registerId, number, previousHash, merkleRoot, createdAt);
        var signature = (await _crypto.SignAsync(Convert.FromHexString(hash), (byte)proposer.Network, proposer.Private)).Value!;
        if (tamperSignature)
            signature[0] ^= 0xFF;

        var data = new Dictionary<string, object?>
        {
            ["DocketId"] = hash,
            ["RegisterId"] = _registerId,
            ["DocketNumber"] = number,
            ["PreviousHash"] = previousHash,
            ["DocketHash"] = hash,
            ["ProposerValidatorId"] = "validator-1",
            ["TransactionIds"] = transactions.Select(t => t.TxId).ToList(),
        };
        if (!omitMerkleRoot) data["MerkleRoot"] = merkleRoot;
        if (!omitCreatedAt) data["CreatedAt"] = createdAt;
        if (!stripSignature)
        {
            data["ProposerSignature"] = legacyShape
                ? new Dictionary<string, object?>
                {
                    ["PublicKey"] = Convert.ToBase64String(proposer.Public),
                    ["SignatureValue"] = Convert.ToBase64String(signature),
                    ["Algorithm"] = AlgorithmMapper.ToAlgorithmName(proposer.Network),
                }
                : new LedgerSignature
                {
                    Algorithm = AlgorithmMapper.ToAlgorithmName(proposer.Network),
                    PublicKey = Base64Url.EncodeToString(proposer.Public),
                    Signature = Base64Url.EncodeToString(signature),
                };
        }

        var docket = new CachedDocket
        {
            RegisterId = _registerId,
            Version = number,
            Data = JsonSerializer.SerializeToUtf8Bytes(data),
            DocketHash = hash,
            PreviousHash = previousHash,
            TransactionIds = transactions.Select(t => t.TxId).ToList(),
            CreatedAt = createdAt,
        };

        if (seal)
        {
            var entry = _cache.GetOrCreate(_registerId);
            foreach (var tx in transactions)
                entry.AddOrUpdateTransaction(Cached(tx));
            entry.AddOrUpdateDocket(docket);
        }

        return docket;
    }

    /// <summary>
    /// The local Register Service, as far as the Peer uses it: it stores each docket the Peer writes, with the
    /// transactions it was given and their docket number, and serves them back.
    /// </summary>
    public sealed class LocalRegister
    {
        public Dictionary<long, DocketModel> Dockets { get; } = new();

        /// <summary>Every docket number a write was attempted for, in order.</summary>
        public List<long> Writes { get; } = [];

        /// <summary>Overrides the write outcome (return false to refuse, or throw); null to store normally.</summary>
        public Func<DocketModel, bool?>? WriteOverride { get; set; }

        /// <summary>When set, the governance history returns an empty page — what the real client returns on an error.</summary>
        public bool HideControlHistory { get; set; }

        /// <summary>When set, docket and transaction reads return null — what the real client returns on an error.</summary>
        public bool FailReads { get; set; }

        /// <summary>When set, transaction reads alone return null (the docket chain still reads).</summary>
        public bool FailTransactionReads { get; set; }

        /// <summary>Docket numbers whose reads return null (an error on those reads only).</summary>
        public HashSet<long> FailDocketReads { get; } = [];

        /// <summary>
        /// A docket as the real client maps it back: transactions as id-only stubs (the caller fetches each by
        /// id), so a consumer cannot read content from the docket response itself.
        /// </summary>
        private static DocketModel? Stub(DocketModel? d) => d is null ? null : new DocketModel
        {
            DocketId = d.DocketId, RegisterId = d.RegisterId, DocketNumber = d.DocketNumber, PreviousHash = d.PreviousHash,
            DocketHash = d.DocketHash, CreatedAt = d.CreatedAt, ProposerValidatorId = d.ProposerValidatorId,
            MerkleRoot = d.MerkleRoot, ProposerSignature = d.ProposerSignature,
            Transactions = d.Transactions.Select(t => new TransactionModel { TxId = t.TxId, RegisterId = t.RegisterId }).ToList(),
        };
        public Mock<IRegisterServiceClient> Client { get; } = new();

        public LocalRegister()
        {
            Client.Setup(c => c.WriteDocketAsync(It.IsAny<DocketModel>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DocketModel d, CancellationToken _) =>
                {
                    Writes.Add(d.DocketNumber);
                    if (WriteOverride?.Invoke(d) is { } overridden)
                        return overridden;
                    // The real RegisterServiceClient.WriteDocketAsync returns FALSE on any non-success status,
                    // a 409 included — it never throws (review F9).
                    if (Dockets.ContainsKey(d.DocketNumber))
                        return false;
                    foreach (var tx in d.Transactions)
                        tx.DocketNumber = (ulong)d.DocketNumber;
                    Dockets[d.DocketNumber] = d;
                    return true;
                });
            // The real client returns NULL on a 404 and on any error alike (review F9).
            Client.Setup(c => c.ReadDocketAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, long n, CancellationToken _) =>
                    FailReads || FailDocketReads.Contains(n) ? null : Stub(Dockets.GetValueOrDefault(n)));
            Client.Setup(c => c.GetTransactionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string id, CancellationToken _) => FailReads || FailTransactionReads ? null :
                    Dockets.Values.SelectMany(d => d.Transactions).FirstOrDefault(t => t.TxId == id));
            Client.Setup(c => c.GetControlTransactionsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, int page, int size, CancellationToken _) =>
                {
                    // The real client returns an EMPTY page on any error (review F9) — HideControlHistory.
                    var control = Dockets.Values
                        .Where(_ => !HideControlHistory)
                        .SelectMany(d => d.Transactions)
                        .Where(t => t.MetaData?.TransactionType == TransactionType.Control)
                        .OrderByDescending(t => t.DocketNumber)
                        .ToList();
                    return new TransactionPage
                    {
                        Page = page, PageSize = size, Total = control.Count,
                        Transactions = control.Skip((page - 1) * size).Take(size).ToList(),
                    };
                });
        }
    }
}
