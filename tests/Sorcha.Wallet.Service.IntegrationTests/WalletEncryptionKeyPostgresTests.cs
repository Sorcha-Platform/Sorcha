// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Data;
using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.Enums;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using Testcontainers.PostgreSql;
using Xunit;

namespace Sorcha.Wallet.Service.IntegrationTests;

/// <summary>
/// SEC-016 PR 8 (design §3.1): the <c>WalletEncryptionKeys</c> table against a REAL PostgreSQL, with
/// the schema applied by <c>MigrateAsync</c> (InitialCreate only), and the real
/// <see cref="EfCoreWalletRepository"/>, <see cref="WalletManager"/>, <see cref="EnvelopeKeyCustodian"/>,
/// <see cref="KeyManagementService"/> and <see cref="CryptoModule"/>.
/// </summary>
/// <remarks>Requires Docker. No silent skip: if the container cannot start, every test fails.</remarks>
public sealed class WalletEncryptionKeyPostgresTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithDatabase("wallet_pr8")
        .WithUsername("sorcha_test")
        .WithPassword("sorcha_test_pass")
        .WithCleanUp(true)
        .Build();

    // Shared so every "node" can decrypt what another wrote; separate DATABASES model separate nodes.
    private readonly LocalEncryptionProvider _encryption = new(Mock.Of<ILogger<LocalEncryptionProvider>>());

    public async ValueTask InitializeAsync() => await _postgres.StartAsync();

    public async ValueTask DisposeAsync() => await _postgres.DisposeAsync();

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed record Node(
        WalletDbContext Db, EfCoreWalletRepository Repository, WalletManager Manager, SaveCounter Saves) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<Node> OpenAsync(string database)
    {
        var connection = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = database }.ConnectionString;
        var dataSource = new NpgsqlDataSourceBuilder(connection).EnableDynamicJson().Build();
        var saves = new SaveCounter();
        var db = new WalletDbContext(new DbContextOptionsBuilder<WalletDbContext>()
            .UseNpgsql(dataSource, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "wallet"))
            .AddInterceptors(saves)
            .Options);
        await db.Database.MigrateAsync();

        var repository = new EfCoreWalletRepository(db, NullLogger<EfCoreWalletRepository>.Instance);
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(_encryption, crypto, new WalletUtilities(), NullLogger<KeyManagementService>.Instance);
        var transactions = new TransactionService(crypto, new HashProvider(), NullLogger<TransactionService>.Instance);
        var manager = new WalletManager(
            kms,
            transactions,
            new DelegationService(repository, NullLogger<DelegationService>.Instance),
            repository,
            new InMemoryEventPublisher(NullLogger<InMemoryEventPublisher>.Instance),
            NullLogger<WalletManager>.Instance,
            Mock.Of<IRecoveryKeyService>(),
            purposeKeyCustodian: new PurposeKeyCustodian(kms, repository, new WalletServicePurposeKeyPlan()),
            envelopeKeyCustodian: new EnvelopeKeyCustodian(kms, repository, transactions));
        return new Node(db, repository, manager, saves);
    }

    [Fact]
    public async Task Migrate_AppliesExactlyInitialCreate_WhichCreatesWalletEncryptionKeys()
    {
        await using var node = await OpenAsync("migrate");

        (await node.Db.Database.GetAppliedMigrationsAsync()).Should().Equal("20260507221206_InitialCreate");
        var indexes = await node.Db.Database.SqlQueryRaw<string>(
            "SELECT indexname AS \"Value\" FROM pg_indexes WHERE schemaname = 'wallet' AND tablename = 'WalletEncryptionKeys'")
            .ToListAsync();
        indexes.Should().Contain("IX_WalletEncryptionKeys_Wallet_Version");
    }

    [Fact]
    public async Task Create_WritesTheKeyInTheSameSave_AndItReadsBackAndDecrypts()
    {
        string address;
        await using (var creating = await OpenAsync("create"))
        {
            var (wallet, _) = await creating.Manager.CreateWalletAsync("w", "ML-DSA-65", "owner-1", "tenant-1", wordCount: 12);
            address = wallet.Address;
            creating.Saves.Count.Should().Be(1, "the wallet, its purpose keys and its encryption key are one write");
        }

        await using var reading = await OpenAsync("create");
        var key = (await reading.Repository.GetEncryptionKeysAsync(address)).Should().ContainSingle().Subject;
        key.Algorithm.Should().Be("ML-KEM-768");
        key.KeyVersion.Should().Be(1);
        key.Status.Should().Be(EncryptionKeyStatus.Active);
        key.BindingSigningAlgorithm.Should().Be("ML-DSA-65");

        var status = await reading.Db.Database.SqlQueryRaw<string>(
            "SELECT \"Status\" AS \"Value\" FROM wallet.\"WalletEncryptionKeys\" WHERE \"WalletAddress\" = {0}", address)
            .SingleAsync();
        status.Should().Be("Active", "the status is stored as its name");

        var payloadKey = RandomNumberGenerator.GetBytes(32);
        var wrap = await new CryptoModule().EncryptAsync(
            payloadKey, (byte)WalletNetworks.ML_KEM_768, Convert.FromBase64String(key.PublicKey));
        (await reading.Manager.DecryptPayloadAsync(address, wrap.Value!, "ML_KEM_768", keyVersion: 1))
            .Should().Equal(payloadKey);
    }

    [Fact]
    public async Task Restore_OnAnotherNode_StoresTheSameEncryptionKey()
    {
        Sorcha.Wallet.Core.Domain.ValueObjects.Mnemonic mnemonic;
        string address;
        string original;
        await using (var a = await OpenAsync("restore_a"))
        {
            var created = await a.Manager.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
            mnemonic = created.Mnemonic;
            address = created.Wallet.Address;
            original = (await a.Repository.GetEncryptionKeysAsync(address)).Single().PublicKey;
        }

        await using (var b = await OpenAsync("restore_b"))
        {
            await b.Manager.RecoverWalletAsync(mnemonic, "w", "ED25519", "owner-1", "tenant-1");
        }

        await using var check = await OpenAsync("restore_b");
        (await check.Repository.GetEncryptionKeysAsync(address)).Single().PublicKey.Should().Be(original);
    }

    [Fact]
    public async Task ASecondKeyForTheSameVersion_IsRefusedByTheUniqueIndex_ButANewVersionIsStored()
    {
        string address;
        WalletEncryptionKey existing;
        await using (var creating = await OpenAsync("unique"))
        {
            var (wallet, _) = await creating.Manager.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
            address = wallet.Address;
            existing = (await creating.Repository.GetEncryptionKeysAsync(address)).Single();
        }

        WalletEncryptionKey Copy(int version) => new()
        {
            WalletAddress = address,
            Algorithm = existing.Algorithm,
            KeyVersion = version,
            DerivationPath = existing.DerivationPath, // every version shares slot 110
            PublicKey = existing.PublicKey,
            EncryptedPrivateKey = existing.EncryptedPrivateKey,
            EncryptionKeyId = existing.EncryptionKeyId,
            BindingSigningAlgorithm = existing.BindingSigningAlgorithm,
            BindingSignature = existing.BindingSignature,
        };

        await using (var node = await OpenAsync("unique"))
        {
            var duplicate = () => node.Repository.AddEncryptionKeyAsync(Copy(1));
            (await duplicate.Should().ThrowAsync<DbUpdateException>()).Which.InnerException
                .Should().BeOfType<PostgresException>()
                .Which.ConstraintName.Should().Be("IX_WalletEncryptionKeys_Wallet_Version");
        }

        await using (var node = await OpenAsync("unique"))
        {
            await node.Repository.AddEncryptionKeyAsync(Copy(2));
            (await node.Repository.GetEncryptionKeysAsync(address)).Select(k => k.KeyVersion)
                .Should().Equal([1, 2], "rotation stores a new version at the same path");
        }
    }

    [Fact]
    public async Task DeletingTheWalletRow_CascadesToItsEncryptionKeys()
    {
        string address;
        await using (var creating = await OpenAsync("cascade"))
        {
            var (wallet, _) = await creating.Manager.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
            address = wallet.Address;
        }

        await using var node = await OpenAsync("cascade");
        (await node.Repository.GetEncryptionKeysAsync(address)).Should().NotBeEmpty();

        await node.Db.Database.ExecuteSqlRawAsync("DELETE FROM wallet.\"Wallets\" WHERE \"Address\" = {0}", address);

        (await node.Repository.GetEncryptionKeysAsync(address)).Should().BeEmpty("the FK cascades");
    }
}
