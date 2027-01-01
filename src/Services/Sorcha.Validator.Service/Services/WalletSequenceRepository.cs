// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.Extensions.Options;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services.Interfaces;

namespace Sorcha.Validator.Service.Services;

/// <summary>
/// Interface for wallet sequence number storage (SEC-AUDIT 4.2).
/// </summary>
public interface IWalletSequenceRepository
{
    /// <summary>
    /// Get the current sequence number for a wallet on a register.
    /// Returns 0 if no transactions have been recorded.
    /// </summary>
    Task<ulong> GetSequenceNumberAsync(string registerId, string walletAddress, CancellationToken ct = default);

    /// <summary>
    /// Claims <paramref name="expectedSequence"/> for <paramref name="transactionId"/> and advances the wallet's
    /// counter. True when the number is the next one (lastKnown + 1) and now belongs to this transaction — or
    /// already belonged to it (re-validation of the same transaction is idempotent). False when another
    /// transaction holds the number (a replay), or the number is not the next one (a gap); a refused claim does
    /// not affect the counter.
    /// </summary>
    /// <remarks>
    /// SEC-016 PR 11c. The counter alone made validation consume: a confirming validator that saw a transaction
    /// twice (a vote retry, <c>RequestVote</c> then <c>ValidateDocket</c>, a re-proposed docket) refused its own
    /// transaction the second time, and nodes could disagree on the same docket depending on what each had seen.
    /// </remarks>
    Task<bool> ValidateAndIncrementAsync(
        string registerId, string walletAddress, ulong expectedSequence, string transactionId, CancellationToken ct = default);
}

/// <summary>
/// MongoDB-backed wallet sequence number repository.
/// Uses atomic findOneAndUpdate for concurrency safety.
/// </summary>
public class WalletSequenceRepository : IWalletSequenceRepository
{
    private readonly IMongoCollection<WalletSequenceDocument> _collection;
    private readonly IMongoCollection<WalletSequenceClaimDocument> _claims;
    private readonly ILogger<WalletSequenceRepository> _logger;
    private bool _indexesCreated;

    public WalletSequenceRepository(
        IMongoClient mongoClient,
        IOptions<ValidatorRegistryConfiguration> config,
        ILogger<WalletSequenceRepository> logger)
    {
        var cfg = config?.Value ?? throw new ArgumentNullException(nameof(config));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var database = mongoClient.GetDatabase(cfg.MongoDatabase);
        _collection = database.GetCollection<WalletSequenceDocument>(cfg.WalletSequencesCollection);
        _claims = database.GetCollection<WalletSequenceClaimDocument>(cfg.WalletSequenceClaimsCollection);
    }

    private async Task EnsureIndexesAsync()
    {
        if (_indexesCreated) return;

        try
        {
            var indexes = new List<CreateIndexModel<WalletSequenceDocument>>
            {
                new(Builders<WalletSequenceDocument>.IndexKeys
                        .Ascending(d => d.RegisterId)
                        .Ascending(d => d.WalletAddress),
                    new CreateIndexOptions { Unique = true })
            };
            await _collection.Indexes.CreateManyAsync(indexes);
            _indexesCreated = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create wallet sequence indexes — will retry");
        }
    }

    /// <inheritdoc/>
    public async Task<ulong> GetSequenceNumberAsync(string registerId, string walletAddress, CancellationToken ct = default)
    {
        await EnsureIndexesAsync();

        var filter = Builders<WalletSequenceDocument>.Filter.And(
            Builders<WalletSequenceDocument>.Filter.Eq(d => d.RegisterId, registerId),
            Builders<WalletSequenceDocument>.Filter.Eq(d => d.WalletAddress, walletAddress));

        var doc = await _collection.Find(filter).FirstOrDefaultAsync(ct);
        return doc?.LastSequenceNumber ?? 0;
    }

    /// <inheritdoc/>
    public async Task<bool> ValidateAndIncrementAsync(
        string registerId, string walletAddress, ulong expectedSequence, string transactionId, CancellationToken ct = default)
    {
        if (expectedSequence == 0) return false; // Guard against ulong underflow
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);

        await EnsureIndexesAsync();

        // 1. Claim the number for this transaction — or learn who already holds it. The claim's id is the
        //    number itself, so a second, different transaction can never hold it too.
        var claimId = $"{registerId}:{walletAddress}:{expectedSequence}";
        try
        {
            await _claims.InsertOneAsync(new WalletSequenceClaimDocument
            {
                Id = claimId,
                RegisterId = registerId,
                WalletAddress = walletAddress,
                SequenceNumber = expectedSequence,
                TransactionId = transactionId,
                ClaimedAt = DateTimeOffset.UtcNow
            }, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var holder = await _claims.Find(c => c.Id == claimId).FirstOrDefaultAsync(ct);
            if (!string.Equals(holder?.TransactionId, transactionId, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Sequence {Sequence} for wallet {WalletAddress} on register {RegisterId} is held by another transaction — replay refused",
                    expectedSequence, walletAddress, registerId);
                return false;
            }

            // The same transaction again: idempotent. Repair the counter if a crash between claim and advance
            // left it one behind.
            await AdvanceAsync(registerId, walletAddress, expectedSequence, ct);
            return await GetSequenceNumberAsync(registerId, walletAddress, ct) >= expectedSequence;
        }

        // 2. Advance the counter — only from lastKnown == expectedSequence - 1 (no gaps).
        if (await AdvanceAsync(registerId, walletAddress, expectedSequence, ct))
            return true;

        // A gap or a lost race: release the claim so the number stays available to its rightful transaction.
        await _claims.DeleteOneAsync(c => c.Id == claimId && c.TransactionId == transactionId, ct);
        return false;
    }

    /// <summary>
    /// Moves the counter from <paramref name="expectedSequence"/> - 1 to <paramref name="expectedSequence"/>,
    /// atomically; creates it at 1 for a wallet's first transaction. False when the counter is elsewhere.
    /// </summary>
    private async Task<bool> AdvanceAsync(string registerId, string walletAddress, ulong expectedSequence, CancellationToken ct)
    {
        var expectedPrevious = expectedSequence - 1;

        // Atomic: only increment if current value matches expectedPrevious
        var filter = Builders<WalletSequenceDocument>.Filter.And(
            Builders<WalletSequenceDocument>.Filter.Eq(d => d.RegisterId, registerId),
            Builders<WalletSequenceDocument>.Filter.Eq(d => d.WalletAddress, walletAddress),
            Builders<WalletSequenceDocument>.Filter.Eq(d => d.LastSequenceNumber, expectedPrevious));

        var update = Builders<WalletSequenceDocument>.Update
            .Set(d => d.LastSequenceNumber, expectedSequence)
            .Set(d => d.LastUpdatedAt, DateTimeOffset.UtcNow);

        var result = await _collection.UpdateOneAsync(filter, update, cancellationToken: ct);

        if (result.MatchedCount > 0)
            return true;

        // If no match, check if this is a first transaction (sequence 1, no existing document)
        if (expectedSequence == 1)
        {
            try
            {
                await _collection.InsertOneAsync(new WalletSequenceDocument
                {
                    Id = $"{registerId}:{walletAddress}",
                    RegisterId = registerId,
                    WalletAddress = walletAddress,
                    LastSequenceNumber = 1,
                    LastUpdatedAt = DateTimeOffset.UtcNow
                }, cancellationToken: ct);
                return true;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                // Another transaction beat us — sequence conflict
                _logger.LogWarning("Sequence conflict for wallet {WalletAddress} on register {RegisterId} — concurrent first transaction",
                    walletAddress, registerId);
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Which transaction holds a wallet sequence number (SEC-016 PR 11c). <c>Id</c> is
    /// <c>{registerId}:{walletAddress}:{sequence}</c>, so a number has at most one holder.
    /// </summary>
    internal class WalletSequenceClaimDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string RegisterId { get; set; } = string.Empty;
        public string WalletAddress { get; set; } = string.Empty;
        public ulong SequenceNumber { get; set; }
        public string TransactionId { get; set; } = string.Empty;
        public DateTimeOffset ClaimedAt { get; set; }
    }

    /// <summary>
    /// MongoDB document for wallet sequence storage.
    /// </summary>
    internal class WalletSequenceDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string RegisterId { get; set; } = string.Empty;
        public string WalletAddress { get; set; } = string.Empty;
        public ulong LastSequenceNumber { get; set; }
        public DateTimeOffset LastUpdatedAt { get; set; }
    }
}
