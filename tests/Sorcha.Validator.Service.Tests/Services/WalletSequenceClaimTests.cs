// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Services;
using Testcontainers.MongoDb;
using Xunit;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 11c: <see cref="WalletSequenceRepository"/> against a real MongoDB. A sequence number is claimed by
/// exactly one transaction; re-validating that transaction is idempotent; another transaction reusing the number
/// is refused; a gap is refused without leaving a claim behind.
/// </summary>
[Trait("Category", "Docker")]
public sealed class WalletSequenceClaimTests : IAsyncLifetime
{
    private const string Register = "register";
    private const string Wallet = "ws1wallet";

    private readonly MongoDbContainer _mongo = new MongoDbBuilder().Build();
    private WalletSequenceRepository _store = null!;
    private IMongoClient _client = null!;
    private string _database = null!;

    public async ValueTask InitializeAsync()
    {
        await _mongo.StartAsync();
        _client = new MongoClient(_mongo.GetConnectionString());
        _database = $"seq-{Guid.NewGuid():N}";
        _store = new WalletSequenceRepository(
            _client, Options.Create(new ValidatorRegistryConfiguration { MongoDatabase = _database }),
            NullLogger<WalletSequenceRepository>.Instance);
    }

    public async ValueTask DisposeAsync() => await _mongo.DisposeAsync();

    [Fact]
    public async Task TheSameTransactionTwice_IsIdempotent()
    {
        (await _store.ValidateAndIncrementAsync(Register, Wallet, 1, "tx-a")).Should().BeTrue();
        (await _store.ValidateAndIncrementAsync(Register, Wallet, 1, "tx-a")).Should().BeTrue();

        (await _store.GetSequenceNumberAsync(Register, Wallet)).Should().Be(1UL);
    }

    [Fact]
    public async Task ADifferentTransactionReusingTheNumber_IsRefused()
    {
        (await _store.ValidateAndIncrementAsync(Register, Wallet, 1, "tx-a")).Should().BeTrue();

        (await _store.ValidateAndIncrementAsync(Register, Wallet, 1, "tx-replay")).Should().BeFalse();
        (await _store.GetSequenceNumberAsync(Register, Wallet)).Should().Be(1UL);
    }

    [Fact]
    public async Task AGap_IsRefused_AndLeavesNoClaim_SoTheNumberStaysAvailable()
    {
        // Number 2 arrives before number 1. Refused — and the refused claim must not keep number 2, or the
        // rightful transaction would be refused as a replay once number 1 arrives.
        (await _store.ValidateAndIncrementAsync(Register, Wallet, 2, "tx-b")).Should().BeFalse();

        (await _store.ValidateAndIncrementAsync(Register, Wallet, 1, "tx-a")).Should().BeTrue();
        (await _store.ValidateAndIncrementAsync(Register, Wallet, 2, "tx-b")).Should().BeTrue();
        (await _store.GetSequenceNumberAsync(Register, Wallet)).Should().Be(2UL);
    }

    [Fact]
    public async Task AClaimWhoseCounterDidNotAdvance_IsRepairedByTheSameTransaction()
    {
        // A crash between claiming the number and advancing the counter: the claim exists, the counter is one
        // behind. The same transaction re-validated repairs it instead of being refused forever.
        (await _store.ValidateAndIncrementAsync(Register, Wallet, 1, "tx-a")).Should().BeTrue();
        await _client.GetDatabase(_database)
            .GetCollection<WalletSequenceRepository.WalletSequenceClaimDocument>("wallet_sequence_claims")
            .InsertOneAsync(new WalletSequenceRepository.WalletSequenceClaimDocument
            {
                Id = $"{Register}:{Wallet}:2", RegisterId = Register, WalletAddress = Wallet,
                SequenceNumber = 2, TransactionId = "tx-b", ClaimedAt = DateTimeOffset.UtcNow,
            });

        (await _store.ValidateAndIncrementAsync(Register, Wallet, 2, "tx-b")).Should().BeTrue();
        (await _store.GetSequenceNumberAsync(Register, Wallet)).Should().Be(2UL);
    }

    [Fact]
    public async Task WalletsAndRegisters_AreIndependent()
    {
        (await _store.ValidateAndIncrementAsync(Register, Wallet, 1, "tx-a")).Should().BeTrue();
        (await _store.ValidateAndIncrementAsync(Register, "ws1other", 1, "tx-o")).Should().BeTrue();
        (await _store.ValidateAndIncrementAsync("register-2", Wallet, 1, "tx-r")).Should().BeTrue();
    }
}
