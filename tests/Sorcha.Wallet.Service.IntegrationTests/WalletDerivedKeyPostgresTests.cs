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
/// SEC-016 D5 = A against a REAL PostgreSQL, with the schema applied by <c>MigrateAsync</c> — so the
/// <c>WalletDerivedKeys</c> table exercised is exactly the one <c>InitialCreate</c> creates — and the
/// real <see cref="EfCoreWalletRepository"/>, <see cref="WalletManager"/>, <see cref="KeyManagementService"/>,
/// <see cref="CryptoModule"/> and <see cref="WalletServicePurposeKeyPlan"/>. No row is hand-built
/// except where a test needs a deliberately invalid one (the uniqueness check).
/// </summary>
/// <remarks>
/// Requires Docker. There is no silent skip: if the container cannot start, every test fails.
/// </remarks>
public sealed class WalletDerivedKeyPostgresTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithDatabase("wallet_d5a")
        .WithUsername("sorcha_test")
        .WithPassword("sorcha_test_pass")
        .WithCleanUp(true)
        .Build();

    // One key-protection provider for the whole class: its DEKs live in memory, so every "node" in a
    // test must share it to decrypt what another wrote. Separate DATABASES model separate nodes.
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

    /// <summary>A fresh scope (context + repository + manager) on <paramref name="database"/>, migrated.</summary>
    private async Task<Node> OpenAsync(string database, IPurposeKeyPlan? plan = null)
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
        var manager = new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), NullLogger<TransactionService>.Instance),
            new DelegationService(repository, NullLogger<DelegationService>.Instance),
            repository,
            new InMemoryEventPublisher(NullLogger<InMemoryEventPublisher>.Instance),
            NullLogger<WalletManager>.Instance,
            Mock.Of<IRecoveryKeyService>(),
            purposeKeyCustodian: new PurposeKeyCustodian(kms, repository, plan ?? new WalletServicePurposeKeyPlan()));
        return new Node(db, repository, manager, saves);
    }

    private static byte[] Digest() => SHA256.HashData("SEC-016 PR 7 postgres"u8.ToArray());

    [Fact]
    public async Task Migrate_AppliesExactlyInitialCreate_WhichCreatesWalletDerivedKeys()
    {
        await using var node = await OpenAsync("migrate");

        (await node.Db.Database.GetAppliedMigrationsAsync()).Should().Equal("20260507221206_InitialCreate");
        var indexes = await node.Db.Database.SqlQueryRaw<string>(
            "SELECT indexname AS \"Value\" FROM pg_indexes WHERE schemaname = 'wallet' AND tablename = 'WalletDerivedKeys'")
            .ToListAsync();
        indexes.Should().Contain(["IX_WalletDerivedKeys_Wallet_Context", "IX_WalletDerivedKeys_Wallet_Path"]);
    }

    [Fact]
    public async Task Create_WritesTheWalletAndEveryContextInOneSave_AndEachContextReadsBackAndSigns()
    {
        string address;
        await using (var creating = await OpenAsync("create"))
        {
            var (wallet, _) = await creating.Manager.CreateWalletAsync("w", "ML-DSA-65", "owner-1", "tenant-1", wordCount: 12);
            address = wallet.Address;
            creating.Saves.Count.Should().Be(1, "the wallet and its purpose keys are one write, so a wallet can never exist without them");
        }

        // A new scope: nothing tracked, everything read from Postgres.
        await using var reading = await OpenAsync("create");
        var stored = await reading.Repository.GetDerivedKeysAsync(address);
        stored.Select(k => k.DerivationContext).Should().BeEquivalentTo(
            new WalletServicePurposeKeyPlan().For("ML-DSA-65").Select(p => p.Context));

        foreach (var context in new[]
                 {
                     SorchaDerivationPaths.RegisterAttestation, SorchaDerivationPaths.RegisterControl,
                     SorchaDerivationPaths.DocketSigning, SorchaDerivationPaths.BlueprintPublish
                 })
        {
            var row = await reading.Repository.GetDerivedKeyAsync(address, SorchaDerivationPaths.ResolvePath(context));
            row.Should().NotBeNull(context);

            var signed = await reading.Manager.SignTransactionWithAlgorithmAsync(address, Digest(), context, isPreHashed: true);
            signed.PublicKey.Should().Equal(Convert.FromBase64String(row!.PublicKey));
            (await new CryptoModule().VerifyAsync(signed.Signature, Digest(), (byte)WalletNetworks.ML_DSA_65, signed.PublicKey))
                .Should().Be(CryptoStatus.Success, context);
        }

        var coKey = await reading.Manager.SignTransactionWithAlgorithmAsync(
            address, Digest(), SorchaDerivationPaths.HaipIssuerSigning, isPreHashed: true);
        (await new CryptoModule().VerifyAsync(coKey.Signature, Digest(), (byte)WalletNetworks.NISTP256, coKey.PublicKey))
            .Should().Be(CryptoStatus.Success, "the stored ES256 co-key signs with its own algorithm");
    }

    [Fact]
    public async Task Restore_OnAnotherNode_StoresIdenticalKeys_AndPersistsNoSeed()
    {
        Sorcha.Wallet.Core.Domain.ValueObjects.Mnemonic mnemonic;
        string address;
        List<(string, string, string, string)> original;
        await using (var a = await OpenAsync("restore_a"))
        {
            var created = await a.Manager.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
            mnemonic = created.Mnemonic;
            address = created.Wallet.Address;
            original = (await a.Repository.GetDerivedKeysAsync(address))
                .Select(k => (k.DerivationContext, k.DerivationPath, k.Algorithm, k.PublicKey)).ToList();
        }

        await using (var b = await OpenAsync("restore_b"))
        {
            await b.Manager.RecoverWalletAsync(mnemonic, "w", "ED25519", "owner-1", "tenant-1");
        }

        await using var check = await OpenAsync("restore_b");
        (await check.Repository.GetDerivedKeysAsync(address))
            .Select(k => (k.DerivationContext, k.DerivationPath, k.Algorithm, k.PublicKey))
            .Should().BeEquivalentTo(original, "a restored wallet must hold the original's keys for every context (F3)");

        // Straight from the column, not through the entity.
        var blob = await check.Db.Database.SqlQueryRaw<string?>(
            "SELECT \"EncryptedMasterKeyBlob\" AS \"Value\" FROM wallet.\"Wallets\" WHERE \"Address\" = {0}", address)
            .SingleAsync();
        blob.Should().BeNull("D5 = A: restore persists no seed");
    }

    [Fact]
    public async Task ReactivatingASoftDeletedWallet_AddsOnlyTheMissingContexts()
    {
        Sorcha.Wallet.Core.Domain.ValueObjects.Mnemonic mnemonic;
        string address;
        Dictionary<string, WalletDerivedKey> before;
        await using (var ledgerOnly = await OpenAsync("reactivate", new LedgerPurposeKeyPlan()))
        {
            var created = await ledgerOnly.Manager.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
            mnemonic = created.Mnemonic;
            address = created.Wallet.Address;
            before = (await ledgerOnly.Repository.GetDerivedKeysAsync(address)).ToDictionary(k => k.DerivationContext);
        }

        // A separate request, as in production (a scoped context per request).
        await using (var deleting = await OpenAsync("reactivate", new LedgerPurposeKeyPlan()))
        {
            await deleting.Manager.DeleteWalletAsync(address);
        }
        before.Should().HaveCount(4);

        await using (var reentering = await OpenAsync("reactivate"))
        {
            await reentering.Manager.RecoverWalletAsync(mnemonic, "w", "ED25519", "owner-1", "tenant-1");
        }

        await using var check = await OpenAsync("reactivate");
        var after = (await check.Repository.GetDerivedKeysAsync(address)).ToDictionary(k => k.DerivationContext);
        after.Keys.Should().BeEquivalentTo(new WalletServicePurposeKeyPlan().For("ED25519").Select(p => p.Context));
        foreach (var (context, key) in before)
        {
            after[context].Id.Should().Be(key.Id, $"{context} was already held and must be left untouched");
            after[context].PublicKey.Should().Be(key.PublicKey);
        }
        (await check.Repository.GetByAddressAsync(address))!.Status.Should().Be(Sorcha.Wallet.Core.Domain.WalletStatus.Active);
    }

    [Fact]
    public async Task ASecondKeyForTheSameContext_IsRefusedByTheUniqueIndex()
    {
        string address;
        WalletDerivedKey existing;
        await using (var creating = await OpenAsync("unique"))
        {
            var (wallet, _) = await creating.Manager.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
            address = wallet.Address;
            existing = (await creating.Repository.GetDerivedKeysAsync(address)).First(k => k.DerivationContext == SorchaDerivationPaths.DocketSigning);
        }

        await using var node = await OpenAsync("unique");
        var duplicate = new WalletDerivedKey
        {
            WalletAddress = address,
            DerivationContext = existing.DerivationContext,
            DerivationPath = "m/44'/0'/0'/0/999", // only the context collides
            Algorithm = existing.Algorithm,
            PublicKey = existing.PublicKey,
            EncryptedPrivateKey = existing.EncryptedPrivateKey,
            EncryptionKeyId = existing.EncryptionKeyId,
        };

        var act = () => node.Repository.AddDerivedKeysAsync([duplicate]);

        var thrown = (await act.Should().ThrowAsync<DbUpdateException>()).Which;
        thrown.InnerException.Should().BeOfType<PostgresException>()
            .Which.ConstraintName.Should().Be("IX_WalletDerivedKeys_Wallet_Context");
    }

    [Fact]
    public async Task DeletingTheWalletRow_CascadesToItsDerivedKeys()
    {
        string address;
        await using (var creating = await OpenAsync("cascade"))
        {
            var (wallet, _) = await creating.Manager.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
            address = wallet.Address;
        }

        await using var node = await OpenAsync("cascade");
        (await node.Repository.GetDerivedKeysAsync(address)).Should().NotBeEmpty();

        // A hard delete of the row (the repository's DeleteAsync is a soft delete and keeps the keys).
        await node.Db.Database.ExecuteSqlRawAsync("DELETE FROM wallet.\"Wallets\" WHERE \"Address\" = {0}", address);

        (await node.Repository.GetDerivedKeysAsync(address)).Should().BeEmpty("the FK cascades");
    }
}
