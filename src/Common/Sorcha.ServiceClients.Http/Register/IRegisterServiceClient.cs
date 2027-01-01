// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Register.Models;
using Sorcha.Register.Models.LocalRelationship;
using Sorcha.Register.Models.Observations;
using Sorcha.Register.Models.Enums;
using Sorcha.ServiceClients.Register.Models;

namespace Sorcha.ServiceClients.Register;

/// <summary>
/// Unified client interface for Register Service operations
/// </summary>
/// <remarks>
/// This interface combines all Register Service operations needed across all consuming services:
/// - Validator Service: Docket read/write, chain height queries
/// - Blueprint Service: Transaction submission, queries, instance tracking
/// - CLI: Transaction and register queries
///
/// All methods use gRPC when available, falling back to HTTP REST endpoints.
/// </remarks>
public interface IRegisterServiceClient
{
    // =========================================================================
    // Docket Operations (Validator Service)
    // =========================================================================

    /// <summary>
    /// Writes a confirmed docket to the Register Service
    /// </summary>
    /// <param name="docket">Confirmed docket with consensus signatures</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if write succeeded</returns>
    /// <remarks>
    /// Used by Validator Service to persist confirmed dockets.
    /// Only validators can write dockets.
    /// </remarks>
    Task<bool> WriteDocketAsync(
        DocketModel docket,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Receipt Operations
    // =========================================================================

    /// <summary>
    /// Writes a batch of receipts to the Register Service.
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="docketNumber">Docket number the receipts belong to</param>
    /// <param name="receipts">Transaction receipts to store</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if write succeeded</returns>
    Task<bool> WriteReceiptBatchAsync(
        string registerId,
        long docketNumber,
        TransactionReceipt[] receipts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a docket by number from the Register Service
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="docketNumber">Docket number (0 = genesis)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Docket, or null if not found</returns>
    Task<DocketModel?> ReadDocketAsync(
        string registerId,
        long docketNumber,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the latest docket for a register
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Latest docket, or null if register is empty</returns>
    Task<DocketModel?> ReadLatestDocketAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the current height (latest docket number) for a register
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Latest docket number, or -1 if register is empty</returns>
    Task<long> GetRegisterHeightAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Sync Status Reporting (Peer Service)
    // =========================================================================

    /// <summary>
    /// Reports peer sync state changes for a register.
    /// Maps sync state to RegisterStatus and updates the register accordingly.
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="syncState">Peer sync state (Subscribing, Syncing, FullyReplicated, Active, Error)</param>
    /// <param name="peerConnectionActive">Whether at least one source peer is connected</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task ReportSyncStatusAsync(
        string registerId,
        string syncState,
        bool peerConnectionActive,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Transaction Operations (Blueprint Service, CLI)
    // =========================================================================

    /// <summary>
    /// Submits a transaction to a register
    /// </summary>
    /// <param name="registerId">Register ID to submit to</param>
    /// <param name="transaction">Transaction to submit</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Stored transaction with confirmation</returns>
    /// <remarks>
    /// Used by Blueprint Service to submit workflow action transactions.
    /// Transaction goes to memory pool awaiting validation.
    /// </remarks>
    Task<TransactionModel> SubmitTransactionAsync(
        string registerId,
        TransactionModel transaction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a transaction by ID from a register
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="transactionId">Transaction ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Transaction, or null if not found</returns>
    Task<TransactionModel?> GetTransactionAsync(
        string registerId,
        string transactionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a paginated list of transactions from a register
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="page">Page number (1-based)</param>
    /// <param name="pageSize">Number of transactions per page</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Paginated transaction list</returns>
    Task<TransactionPage> GetTransactionsAsync(
        string registerId,
        int page = 1,
        int pageSize = 20,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets transactions for a specific wallet address
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="walletAddress">Wallet address to query</param>
    /// <param name="page">Page number (1-based)</param>
    /// <param name="pageSize">Number of transactions per page</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Paginated transaction list</returns>
    Task<TransactionPage> GetTransactionsByWalletAsync(
        string registerId,
        string walletAddress,
        int page = 1,
        int pageSize = 20,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets transactions that reference a given previous transaction ID.
    /// Used for fork detection and chain integrity auditing.
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="prevTxId">Previous transaction ID to query</param>
    /// <param name="page">Page number (1-based)</param>
    /// <param name="pageSize">Number of transactions per page</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Paginated transaction list</returns>
    Task<TransactionPage> GetTransactionsByPrevTxIdAsync(
        string registerId,
        string prevTxId,
        int page = 1,
        int pageSize = 20,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all transactions associated with a workflow instance
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="instanceId">Workflow instance ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of transactions for the instance, ordered by execution time</returns>
    /// <remarks>
    /// Used by Blueprint Service for state reconstruction during action execution.
    /// Returns all transactions that belong to the same workflow instance.
    /// </remarks>
    Task<List<TransactionModel>> GetTransactionsByInstanceIdAsync(
        string registerId,
        string instanceId,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Governance Operations
    // =========================================================================

    /// <summary>
    /// Gets all Control transactions for a register (governance operations)
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="page">Page number (1-based)</param>
    /// <param name="pageSize">Number of transactions per page</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Paginated list of Control transactions</returns>
    Task<TransactionPage> GetControlTransactionsAsync(
        string registerId,
        int page = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Submits a governance proposal (add/remove member, transfer ownership)
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="request">Governance proposal details</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Proposal response with transaction ID, or null on failure</returns>
    Task<Models.GovernanceProposalResponse?> ProposeGovernanceOperationAsync(
        string registerId,
        Models.GovernanceProposalRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets paginated governance proposals from Control TX history
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="page">Page number (1-based)</param>
    /// <param name="pageSize">Number of proposals per page</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Paginated list of governance proposals</returns>
    Task<Models.GovernanceProposalPage> GetGovernanceProposalsAsync(
        string registerId,
        int page = 1,
        int pageSize = 20,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Blueprint Publishing (Blueprint Service → Register Service)
    // =========================================================================

    /// <summary>
    /// Gets the governance roster for a register.
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>
    /// Which of three things happened (#1659): the roster was read; the register has no sealed roster
    /// (404: an unknown register, or one whose genesis has not sealed yet); or it could not be read.
    /// These used to collapse into one null, and callers reported all three as the caller lacking a role.
    /// </returns>
    Task<GovernanceRosterLookup> GetGovernanceRosterAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes a blueprint definition to a register and returns the identity the register assigned
    /// it (Feature 195).
    /// </summary>
    /// <param name="registerId">Target register ID</param>
    /// <param name="blueprintId">Blueprint ID</param>
    /// <param name="blueprintJson">Serialized blueprint JSON — MUST be the $ref-flattened definition</param>
    /// <param name="publishedBy">Publisher identity</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>
    /// The outcome, or <c>null</c> when the publish failed. The caller RECORDS
    /// <see cref="BlueprintPublicationResult.PublicationTxId"/>; it must never recompute it — the
    /// Register Service is the one producer of that value.
    /// </returns>
    Task<BlueprintPublicationResult?> PublishBlueprintToRegisterAsync(
        string registerId,
        string blueprintId,
        string blueprintJson,
        string publishedBy,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Participant Query Operations
    // =========================================================================

    /// <summary>
    /// Gets a paginated list of published participants on a register
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="top">Number of items to return</param>
    /// <param name="statusFilter">Status filter (active, deprecated, revoked, all)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Paginated participant list</returns>
    Task<Sorcha.ServiceClients.Register.Models.ParticipantPage> GetPublishedParticipantsAsync(
        string registerId,
        int skip = 0,
        int top = 20,
        string? statusFilter = "active",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a published participant by wallet address
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="walletAddress">Wallet address to look up</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Published participant record, or null if not found</returns>
    Task<Sorcha.ServiceClients.Register.Models.PublishedParticipantRecord?> GetPublishedParticipantByAddressAsync(
        string registerId,
        string walletAddress,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a published participant by ID
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="participantId">Participant ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Published participant record, or null if not found</returns>
    Task<Sorcha.ServiceClients.Register.Models.PublishedParticipantRecord?> GetPublishedParticipantByIdAsync(
        string registerId,
        string participantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves a participant by blueprint role ID and optional organisation name.
    /// Used for dynamic participant resolution at action execution time.
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="participantId">Blueprint participant/role ID</param>
    /// <param name="orgName">Optional organisation name filter</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Published participant record, or null if not found. Returns null if revoked.</returns>
    Task<Sorcha.ServiceClients.Register.Models.PublishedParticipantRecord?> ResolveParticipantAsync(
        string registerId,
        string participantId,
        string? orgName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves a participant's public key by wallet address for field-level encryption
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="walletAddress">Wallet address to resolve</param>
    /// <param name="algorithm">Optional algorithm filter</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Public key resolution, or null if not found. Throws if revoked (410).</returns>
    Task<Sorcha.ServiceClients.Register.Models.PublicKeyResolution?> ResolvePublicKeyAsync(
        string registerId,
        string walletAddress,
        string? algorithm = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Batch resolves public keys for multiple wallet addresses
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="request">Batch request with wallet addresses and optional algorithm filter</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Batch response with resolved, not-found, and revoked addresses</returns>
    Task<Sorcha.ServiceClients.Register.Models.BatchPublicKeyResponse> ResolvePublicKeysBatchAsync(
        string registerId,
        Sorcha.ServiceClients.Register.Models.BatchPublicKeyRequest request,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // System Register Operations
    // =========================================================================

    /// <summary>
    /// Checks whether a blueprint exists in the system register
    /// </summary>
    /// <param name="blueprintId">Blueprint identifier to check</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if the blueprint exists and is active in the system register</returns>
    Task<bool> SystemRegisterBlueprintExistsAsync(
        string blueprintId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a blueprint's definition JSON from the system register, or <c>null</c> when it is not
    /// published there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The system register is where blueprints that the platform itself executes are seeded —
    /// <c>register-governance-v1</c> among them (<c>SystemRegisterBootstrapper</c>). They are
    /// deliberately NOT in the Blueprint Service store: <c>BlueprintRecoveryService</c> rejects them
    /// with <c>no_provenance</c>. So a consumer that resolves blueprints only through the Blueprint
    /// Service cannot see them at all — which is how Feature 189 T054's first attempt failed every
    /// governance transaction on every register with <c>VAL_SCHEMA_001</c>.
    /// </para>
    /// <para>
    /// Reads the SSR ledger, so it answers on any node holding a replica — including a subscriber
    /// that never seeded anything itself.
    /// </para>
    /// </remarks>
    /// <param name="blueprintId">Blueprint identifier as published to the system register.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The blueprint definition JSON, or null when absent or unreachable.</returns>
    Task<string?> GetSystemRegisterBlueprintJsonAsync(
        string blueprintId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the publication transaction id of the CURRENT system-register definition of a blueprint
    /// (<c>SystemRegisterEntry.PublicationTransactionId</c>). Uncached by design — the caller compares
    /// a pin to what is current right now.
    /// </summary>
    /// <param name="blueprintId">Blueprint identifier as published to the system register.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The publication id, or null when absent, unreadable or unreachable.</returns>
    Task<string?> GetSystemRegisterBlueprintPublicationIdAsync(
        string blueprintId,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Recovery / Internal Discovery
    // =========================================================================

    /// <summary>
    /// Gets all registers via the internal discovery endpoint (no auth).
    /// Used by Blueprint Service during startup recovery.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of register summaries, or empty list on failure</returns>
    Task<List<InternalRegisterInfo>> GetInternalRegistersAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Notifies the Register Service of a subscription change (subscribe or unsubscribe).
    /// Called by the Tenant Service after creating or removing a register subscription.
    /// Uses the internal anonymous endpoint — no auth header required.
    /// </summary>
    /// <param name="request">Subscription notification with action, registerId, and optional metadata</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Response with current sync state, or null on failure</returns>
    Task<SubscriptionNotificationResponse?> NotifySubscriptionAsync(
        SubscriptionNotificationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets published blueprints for a register (recovery/discovery).
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Published blueprints response, or null on failure</returns>
    Task<PublishedBlueprintsResponse?> GetPublishedBlueprintsAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Register Management (All Services)
    // =========================================================================

    /// <summary>
    /// Gets register information by ID
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Register information, or null if not found</returns>
    Task<Sorcha.Register.Models.Register?> GetRegisterAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a register's ACTIVE crypto policy (<c>GET /api/registers/{id}/crypto-policy</c>): the latest
    /// sealed policy update, else the genesis policy, else the default.
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The policy, or <c>null</c> when it cannot be read. A caller deciding a security posture
    /// from it must treat <c>null</c> as the strictest reading (SEC-016: post-quantum key wrapping only).</returns>
    Task<Sorcha.Register.Models.CryptoPolicy?> GetCryptoPolicyAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new register
    /// </summary>
    /// <param name="registerId">Unique register ID</param>
    /// <param name="name">Register name</param>
    /// <param name="blueprintId">Associated blueprint ID</param>
    /// <param name="owner">Owner principal</param>
    /// <param name="tenant">Tenant ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created register information</returns>
    Task<Sorcha.Register.Models.Register> CreateRegisterAsync(
        string registerId,
        string name,
        string blueprintId,
        string owner,
        string tenant,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Initiates the two-phase owner-attestation register-creation ceremony (Phase 1) via
    /// <c>POST /api/registers/initiate</c>. The server generates the register id and returns one
    /// <see cref="AttestationToSign"/> per owner/admin; each carries a hex-encoded SHA-256 hash
    /// (<see cref="AttestationToSign.DataToSign"/>) that the caller must sign with the owner wallet
    /// before calling <see cref="FinalizeRegisterCreationAsync"/>.
    /// </summary>
    /// <param name="request">Initiation request (name, owners, devMode, metadata, advertise, purpose, …).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The initiation response with the generated register id, attestations to sign, nonce, and expiry.</returns>
    /// <remarks>
    /// Server-to-service surface. The caller is expected to be a service principal that can manage
    /// registers. Throws on a non-success status — the ceremony has no partial-success state.
    /// </remarks>
    Task<InitiateRegisterCreationResponse> InitiateRegisterCreationAsync(
        InitiateRegisterCreationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finalises the two-phase register-creation ceremony (Phase 2) via
    /// <c>POST /api/registers/finalize</c>. Submits the signed attestations; the server verifies each
    /// signature against the hash it stored at initiation, seals the genesis transaction, and creates
    /// the register.
    /// </summary>
    /// <param name="request">Finalisation request (register id, nonce, and one signed attestation per owner/admin).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The finalisation response with the created register id and genesis transaction id.</returns>
    /// <remarks>
    /// Server-to-service surface. Throws on a non-success status (e.g. 401 on a signature mismatch,
    /// 408 if the 5-minute window lapsed).
    /// </remarks>
    Task<FinalizeRegisterCreationResponse> FinalizeRegisterCreationAsync(
        FinalizeRegisterCreationRequest request,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Policy Operations
    // =========================================================================

    /// <summary>
    /// Gets the current policy for a register
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Register policy response, or null if not found</returns>
    Task<RegisterPolicyResponse?> GetRegisterPolicyAsync(
        string registerId,
        CancellationToken ct = default);

    /// <summary>
    /// Gets the policy version history for a register
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="page">Page number (1-based)</param>
    /// <param name="pageSize">Number of versions per page</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Policy history response, or null if not found</returns>
    Task<PolicyHistoryResponse?> GetPolicyHistoryAsync(
        string registerId,
        int page = 1,
        int pageSize = 20,
        CancellationToken ct = default);

    // =========================================================================
    // Feature 108 — Local relationship + sync state + observation intake
    // =========================================================================

    /// <summary>
    /// Reports a peer-advert height observation to Register.Service for inclusion in the
    /// sync-state network-height high-water-mark (Feature 108).
    /// </summary>
    Task ReportPeerHeightAsync(
        PeerHeightObservation observation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports a validator sealing progress observation to Register.Service (Feature 108).
    /// Rejected by the server if the caller's validator key is not on the register's roster.
    /// </summary>
    Task ReportValidatorSealingAsync(
        ValidatorSealingObservation observation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the local node's derived role set for the register (Feature 108).
    /// </summary>
    /// <returns>Relationship record, or null when the register is not held locally.</returns>
    Task<RegisterLocalRelationship?> GetLocalRelationshipAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the current typed sync state view for the register (Feature 108).
    /// </summary>
    /// <returns>Sync-state view, or null when the register is not held locally.</returns>
    Task<RegisterSyncStateView?> GetSyncStateAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists register IDs on whose roster the caller's validator public key appears (Feature 108).
    /// Used by Validator.Service at startup and on relationship-change events to seed its
    /// monitoring enrolment. The public key is passed via the <c>X-Validator-Public-Key</c> header
    /// by the client implementation.
    /// </summary>
    /// <returns>
    /// The list of register IDs (possibly empty if the validator is not on any roster), OR
    /// <c>null</c> if the lookup itself failed (HTTP error, network exception, etc.).
    /// Callers MUST distinguish: empty list = "validator is on no rosters, prune anything we
    /// currently monitor"; null = "lookup failed, don't change anything". Conflating the two
    /// triggers issue #787 (the validator wedges every monitored register on a single transient
    /// failure of the lookup endpoint).
    /// </returns>
    Task<IReadOnlyList<string>?> GetMyValidatedRegistersAsync(
        byte[] validatorPublicKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetch register-service statistics. Optional <paramref name="registerIds"/> scopes the counts
    /// to the listed registers (used by Tenant Service to build org-scoped dashboard stats).
    /// </summary>
    /// <param name="registerIds">Optional register-id filter; null/empty returns platform-wide counts.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Register count + transaction count, scoped per the filter.</returns>
    Task<RegisterStatsResponse> GetStatsAsync(
        IReadOnlyList<string>? registerIds = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches per-register transaction statistics (unique wallets/senders/recipients, payload totals,
    /// earliest/latest transaction timestamps) via <c>GET /api/query/stats?registerId=</c>.
    /// </summary>
    /// <param name="registerId">Register ID to compute statistics for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The register's transaction statistics, or null if the register was not found / the call failed.</returns>
    Task<RegisterTransactionStatistics?> GetRegisterTransactionStatsAsync(
        string registerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches a summary list of registers (most-recently created first), used for inventory dashboards.
    /// Calls <c>GET /api/registers/</c> and orders/truncates client-side.
    /// </summary>
    /// <param name="limit">Maximum number of registers to return (most recent first).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The most-recently created registers, or an empty list on failure.</returns>
    Task<IReadOnlyList<RegisterSummaryInfo>> GetRecentRegistersAsync(
        int limit = 10,
        CancellationToken cancellationToken = default);

    // =========================================================================
    // Feature 079 — Transaction verification + lifecycle (Feature 140 MCP surface)
    // =========================================================================

    /// <summary>
    /// Gets the lifecycle status of a transaction (active / revoked / superseded) via
    /// <c>GET /api/registers/{registerId}/transactions/{txId}/status</c>. The status is derived
    /// server-side by checking for revocation transactions that reference the target.
    /// </summary>
    /// <param name="registerId">Register containing the transaction.</param>
    /// <param name="transactionId">Transaction ID to query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The lifecycle status, or null if the transaction was not found / the call failed.</returns>
    Task<TransactionStatusResponse?> GetTransactionStatusAsync(
        string registerId,
        string transactionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a Merkle inclusion proof for a sealed transaction via
    /// <c>GET /api/registers/{registerId}/transactions/{txId}/inclusion-proof</c>.
    /// </summary>
    /// <param name="registerId">Register containing the transaction.</param>
    /// <param name="transactionId">Transaction ID to prove inclusion of.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The inclusion proof, or null if the transaction was not found, not yet sealed, or the call failed.</returns>
    Task<MerkleInclusionProof?> GetInclusionProofAsync(
        string registerId,
        string transactionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a portable offline verification bundle for a sealed transaction via
    /// <c>GET /api/registers/{registerId}/transactions/{txId}/verification-bundle</c>.
    /// </summary>
    /// <param name="registerId">Register containing the transaction.</param>
    /// <param name="transactionId">Transaction ID to export a bundle for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The outcome: the bundle on success, or a <see cref="VerificationBundleRefusal"/> carrying
    /// the Register Service's actual HTTP status and reason (#1680 — a 404 "no such transaction"
    /// and a 409 "not sealed yet" are different situations and must not be collapsed together).
    /// Null only when the response itself could not be read (deserialize failure, transport error).
    /// </returns>
    Task<VerificationBundleOutcome?> GetVerificationBundleAsync(
        string registerId,
        string transactionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Submits a transaction revocation via
    /// <c>POST /api/registers/{registerId}/transactions/revoke</c>. Creates a new revocation
    /// transaction that marks the target transaction as revoked or superseded.
    /// </summary>
    /// <param name="registerId">Register containing the target transaction.</param>
    /// <param name="request">Revocation request (target tx id, reason, optional superseding tx and metadata).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The revocation result (revocation tx id + accepted flag), or null on failure.</returns>
    Task<RevokeTransactionResult?> RevokeTransactionAsync(
        string registerId,
        RevokeTransactionClientRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Request to revoke a transaction (Feature 079 / Feature 140 MCP surface). Mirrors the
/// Register Service's <c>RevokeTransactionRequest</c> body shape.
/// </summary>
public sealed record RevokeTransactionClientRequest
{
    /// <summary>Transaction ID to revoke.</summary>
    public required string OriginalTxId { get; init; }

    /// <summary>
    /// Revocation reason. One of: Superseded, Erroneous, Compromised, Expired, Withdrawn, Regulatory.
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>Replacement transaction ID (required when <see cref="Reason"/> is Superseded).</summary>
    public string? SupersededByTxId { get; init; }

    /// <summary>Additional context metadata (max 10 entries).</summary>
    public Dictionary<string, string>? Metadata { get; init; }

    /// <summary>Wallet address of the signer submitting the revocation.</summary>
    public string? SignerWalletAddress { get; init; }
}

/// <summary>
/// Result of a transaction revocation submission.
/// </summary>
public sealed record RevokeTransactionResult
{
    /// <summary>ID of the newly-created revocation transaction.</summary>
    public string RevocationTxId { get; init; } = string.Empty;

    /// <summary>The original transaction ID that was revoked.</summary>
    public string OriginalTxId { get; init; } = string.Empty;

    /// <summary>Server-reported status string (e.g. "submitted").</summary>
    public string Status { get; init; } = string.Empty;
}

/// <summary>
/// Per-register transaction statistics returned by <c>GET /api/query/stats</c>.
/// </summary>
public class RegisterTransactionStatistics
{
    /// <summary>Total number of transactions in the register.</summary>
    public int TotalTransactions { get; set; }

    /// <summary>Number of unique wallets involved (senders + recipients).</summary>
    public int UniqueWallets { get; set; }

    /// <summary>Number of unique sender addresses.</summary>
    public int UniqueSenders { get; set; }

    /// <summary>Number of unique recipient addresses.</summary>
    public int UniqueRecipients { get; set; }

    /// <summary>Total number of payloads across all transactions.</summary>
    public long TotalPayloads { get; set; }

    /// <summary>Timestamp of the earliest transaction, if any.</summary>
    public DateTime? EarliestTransaction { get; set; }

    /// <summary>Timestamp of the most recent transaction, if any.</summary>
    public DateTime? LatestTransaction { get; set; }
}

/// <summary>
/// Summary information about a register for inventory listings.
/// </summary>
/// <remarks>
/// Bound from <c>GET /api/registers/</c>, which serialises
/// <see cref="Sorcha.Register.Models.Register"/> directly. Every property here must exist on that
/// model, and must be typed to accept the token the Register Service actually writes — that service
/// applies no JSON options, so an enum without its own converter goes on the wire as an INTEGER.
/// <para>
/// There is deliberately no <c>TenantId</c>: <see cref="Sorcha.Register.Models.Register"/> has no
/// tenant or organisation field, and the endpoint sends none. It was declared here anyway and so
/// bound to nothing, leaving every consumer reporting an empty owner for every register. A register
/// is not owned by one tenant in this model — organisations SUBSCRIBE to registers — so there is no
/// value to populate it from. Do not re-add it.
/// </para>
/// </remarks>
public class RegisterSummaryInfo
{
    /// <summary>Register unique identifier.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Register display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Current status. Typed as the enum, not a string: <c>GET /api/registers/</c> serialises this
    /// as a NUMBER (the Register Service registers no JSON options, so enums go on the wire as
    /// integers under the web defaults). A <c>string</c> here threw
    /// <c>JsonException: Cannot get the value of a token type 'Number' as a string</c>, which
    /// <see cref="RegisterServiceClient.GetRecentRegistersAsync"/> caught and turned into an empty
    /// list — so every consumer reported "0 registers" on a node that had them (#1613).
    /// </summary>
    public RegisterStatus Status { get; set; } = RegisterStatus.Offline;

    /// <summary>Current chain height (number of dockets).</summary>
    public long Height { get; set; }

    /// <summary>When the register was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Register-service statistics payload.
/// </summary>
public class RegisterStatsResponse
{
    /// <summary>Count of registers (platform-wide or, when filtered, the listed register count).</summary>
    public int RegisterCount { get; set; }

    /// <summary>Sum of transaction counts across the in-scope registers.</summary>
    public int TransactionCount { get; set; }
}

/// <summary>
/// Paginated transaction results
/// </summary>
public class TransactionPage
{
    /// <summary>
    /// Current page number (1-based)
    /// </summary>
    public int Page { get; set; }

    /// <summary>
    /// Number of items per page
    /// </summary>
    public int PageSize { get; set; }

    /// <summary>
    /// Total number of transactions across all pages
    /// </summary>
    public int Total { get; set; }

    /// <summary>
    /// Total number of pages
    /// </summary>
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling((double)Total / PageSize) : 0;

    /// <summary>
    /// Transactions for this page
    /// </summary>
    public List<TransactionModel> Transactions { get; set; } = new();
}

/// <summary>
/// Docket model used by Validator Service
/// </summary>
/// <remarks>
/// This is a simplified docket model for the consolidated client.
/// Validator Service has its own more detailed Docket model.
/// </remarks>
public class DocketModel
{
    /// <summary>Identifier of the docket.</summary>
    public required string DocketId { get; init; }
    /// <summary>Identifier of the register.</summary>
    public required string RegisterId { get; init; }
    /// <summary>Numeric value for docket number.</summary>
    public required long DocketNumber { get; init; }
    /// <summary>The previous hash.</summary>
    public string? PreviousHash { get; init; }
    /// <summary>The docket hash.</summary>
    public required string DocketHash { get; init; }
    /// <summary>Server timestamp when the record was created (UTC).</summary>
    public required DateTimeOffset CreatedAt { get; init; }
    /// <summary>Collection of transactions associated with this resource.</summary>
    public required List<TransactionModel> Transactions { get; init; }
    /// <summary>Identifier of the proposer validator.</summary>
    public required string ProposerValidatorId { get; init; }
    /// <summary>The merkle root.</summary>
    public required string MerkleRoot { get; init; }
    /// <summary>
    /// Validator votes that carried this docket to consensus. Empty in single-validator mode (no
    /// consensus engine), which is valid — see <see cref="Sorcha.Register.Models.DocketHeader.Votes"/>.
    /// </summary>
    /// <remarks>
    /// Added by Feature 187 (#1371). The contract previously carried no votes at all, so quorum
    /// evidence could not reach the ledger even though the validator held it.
    /// </remarks>
    public List<Sorcha.Register.Models.ConsensusVote> Votes { get; init; } = new();

    /// <summary>
    /// The proposing validator's signature over <see cref="DocketHash"/>, with algorithm and public key
    /// (SEC-016 PR 10). Persisted as <see cref="Sorcha.Register.Models.DocketHeader.ProposerSignature"/>.
    /// Null on a docket read from a register that predates it.
    /// </summary>
    /// <remarks>
    /// Omitted from JSON when null. The Peer Service serialises this model into its docket cache and
    /// reads <c>ProposerSignature</c> back to verify it, so a present-but-null element must not appear.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Sorcha.Register.Models.LedgerSignature? ProposerSignature { get; init; }

    /// <summary>
    /// True when the Peer Service is writing a docket replicated from another node (SEC-016 PR 10d). The
    /// Register then verifies signer identity as history and records the verdict, never refusing.
    /// Not serialised with the model (the Peer caches this model as JSON); sent on the write request.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReplicatedFromPeer { get; init; }
}

/// <summary>
/// Response from the governance roster endpoint
/// </summary>
public class GovernanceRosterResponse
{
    /// <summary>Identifier of the register.</summary>
    public string RegisterId { get; set; } = string.Empty;
    /// <summary>Collection of members associated with this resource.</summary>
    public List<RosterMember> Members { get; set; } = [];
    /// <summary>Numeric value for member count.</summary>
    public int MemberCount { get; set; }
    /// <summary>Numeric value for control transaction count.</summary>
    public int ControlTransactionCount { get; set; }
    /// <summary>Identifier of the last control tx.</summary>
    public string? LastControlTxId { get; set; }
}

/// <summary>The outcome of reading a register's governance roster (#1659).</summary>
public enum GovernanceRosterLookupStatus
{
    /// <summary>The roster was read. <see cref="GovernanceRosterLookup.Roster"/> is set.</summary>
    Found,

    /// <summary>
    /// The Register Service holds no sealed roster for the register: the register is unknown, or its
    /// genesis has not sealed yet. The second is transient; a new register's genesis seals in seconds.
    /// </summary>
    NotFound,

    /// <summary>The roster could not be read: a non-404 failure status or a transport error.</summary>
    Unavailable,
}

/// <summary>
/// Result of <see cref="IRegisterServiceClient.GetGovernanceRosterAsync"/>. Keeps "no roster yet" and
/// "could not read it" apart from "read it", so a caller never reports either as an authority failure.
/// </summary>
/// <param name="Status">What happened.</param>
/// <param name="Roster">The roster, when <paramref name="Status"/> is <see cref="GovernanceRosterLookupStatus.Found"/>.</param>
/// <param name="HttpStatus">The Register Service's status code when it responded with a failure; null for a transport error.</param>
public sealed record GovernanceRosterLookup(
    GovernanceRosterLookupStatus Status,
    GovernanceRosterResponse? Roster = null,
    int? HttpStatus = null)
{
    /// <summary>The roster was read.</summary>
    public static GovernanceRosterLookup Found(GovernanceRosterResponse roster) =>
        new(GovernanceRosterLookupStatus.Found, roster ?? throw new ArgumentNullException(nameof(roster)));

    /// <summary>No sealed roster exists for the register.</summary>
    public static GovernanceRosterLookup NotFound() => new(GovernanceRosterLookupStatus.NotFound, null, 404);

    /// <summary>The roster could not be read.</summary>
    public static GovernanceRosterLookup Unavailable(int? httpStatus = null) =>
        new(GovernanceRosterLookupStatus.Unavailable, null, httpStatus);
}

/// <summary>
/// A member of the governance roster
/// </summary>
public class RosterMember
{
    /// <summary>The subject.</summary>
    public string Subject { get; set; } = string.Empty;
    /// <summary>The role.</summary>
    public string Role { get; set; } = string.Empty;
    /// <summary>Cryptographic algorithm identifier.</summary>
    public string Algorithm { get; set; } = string.Empty;
    /// <summary>Timestamp at which granted occurred (UTC).</summary>
    public DateTimeOffset GrantedAt { get; set; }
}

/// <summary>
/// Response containing the current policy for a register
/// </summary>
public class RegisterPolicyResponse
{
    /// <summary>
    /// Register ID the policy belongs to
    /// </summary>
    public string RegisterId { get; set; } = string.Empty;

    /// <summary>
    /// The current register policy, or null if no policy is set
    /// </summary>
    public RegisterPolicy? Policy { get; set; }

    /// <summary>
    /// Whether this is the default policy (no custom policy has been set)
    /// </summary>
    public bool IsDefault { get; set; }
}

/// <summary>
/// Paginated response containing policy version history for a register
/// </summary>
public class PolicyHistoryResponse
{
    /// <summary>
    /// Register ID the policy history belongs to
    /// </summary>
    public string RegisterId { get; set; } = string.Empty;

    /// <summary>
    /// List of policy version entries
    /// </summary>
    public List<PolicyVersionEntry> Versions { get; set; } = [];

    /// <summary>
    /// Current page number (1-based)
    /// </summary>
    public int Page { get; set; }

    /// <summary>
    /// Number of items per page
    /// </summary>
    public int PageSize { get; set; }

    /// <summary>
    /// Total number of versions across all pages
    /// </summary>
    public int TotalCount { get; set; }

    /// <summary>
    /// Total number of pages
    /// </summary>
    public int TotalPages { get; set; }
}

/// <summary>
/// A single version entry in the policy history
/// </summary>
public class PolicyVersionEntry
{
    /// <summary>
    /// Policy version number
    /// </summary>
    public int Version { get; set; }

    /// <summary>
    /// The policy at this version
    /// </summary>
    public RegisterPolicy? Policy { get; set; }

    /// <summary>
    /// Transaction ID that committed this policy version
    /// </summary>
    public string? TxId { get; set; }

    /// <summary>
    /// When this policy version was committed
    /// </summary>
    public DateTimeOffset CommittedAt { get; set; }
}

/// <summary>
/// Minimal register info returned by the internal discovery endpoint
/// </summary>
public class InternalRegisterInfo
{
    /// <summary>Unique identifier for the resource.</summary>
    public string Id { get; set; } = string.Empty;
    /// <summary>Human-readable name.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Numeric value for height.</summary>
    public long Height { get; set; }
    /// <summary>Current status of the resource.</summary>
    public string Status { get; set; } = string.Empty;
}

/// <summary>
/// Response from the published blueprints recovery endpoint
/// </summary>
public class PublishedBlueprintsResponse
{
    /// <summary>Identifier of the register.</summary>
    public string RegisterId { get; set; } = string.Empty;
    /// <summary>Collection of blueprints associated with this resource.</summary>
    public List<PublishedBlueprintEntry> Blueprints { get; set; } = [];
    /// <summary>Numeric value for register height.</summary>
    public long RegisterHeight { get; set; }
    /// <summary>Timestamp at which queried occurred (UTC).</summary>
    public DateTimeOffset QueriedAt { get; set; }
}

/// <summary>
/// A single published blueprint entry
/// </summary>
public class PublishedBlueprintEntry
{
    /// <summary>Identifier of the blueprint.</summary>
    public string BlueprintId { get; set; } = string.Empty;
    /// <summary>
    /// The publication transaction id — <b>this definition's identity</b> (Feature 195).
    /// </summary>
    /// <remarks>
    /// It is also the digest of the canonical definition, so a recovering node verifies provenance by
    /// recomputing the publication id from <see cref="BlueprintJson"/> and comparing it to this
    /// value. Self-anchoring: unlike the separately-sealed <c>contentHash</c> it replaced, an id
    /// cannot disagree with the content it identifies.
    /// </remarks>
    public string TransactionId { get; set; } = string.Empty;
    /// <summary>The published by.</summary>
    public string PublishedBy { get; set; } = string.Empty;
    /// <summary>Timestamp at which published occurred (UTC).</summary>
    public DateTimeOffset PublishedAt { get; set; }
    /// <summary>The blueprint json.</summary>
    public string BlueprintJson { get; set; } = string.Empty;
}

/// <summary>
/// The outcome of publishing a blueprint definition to a register (Feature 195).
/// </summary>
public class BlueprintPublicationResult
{
    /// <summary>
    /// The definition's identity, assigned by the Register Service — the id of the transaction that
    /// published it. Callers RECORD this; recomputing it locally is what
    /// <c>scripts/check-publication-id-owner.ps1</c> forbids.
    /// </summary>
    public string PublicationTxId { get; set; } = string.Empty;

    /// <summary>
    /// True when this exact definition was already on the register, so no new transaction was
    /// written.
    /// </summary>
    /// <remarks>
    /// Identical content yields an identical id, so republishing an unchanged definition is a genuine
    /// no-op — but it must be <b>distinguishable</b> from a real publish. Before Feature 195 it was
    /// not: a republish deduped to a version-blind transaction id and was silently dropped while the
    /// endpoint answered 200 and the caller logged success (issue #1563).
    /// </remarks>
    public bool AlreadyPublished { get; set; }
}
