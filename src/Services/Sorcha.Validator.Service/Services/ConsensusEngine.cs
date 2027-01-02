// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Sorcha.Validator.Grpc.V1;
using Sorcha.ServiceClients.Wallet;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Peer;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services.Interfaces;
using System.Diagnostics;
using Sorcha.Register.Models;
using Sorcha.Register.Core.Services;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Utilities;
using Sorcha.Validator.Core.Validators;
using Sorcha.Wallet.Contracts.Constants;
// The gRPC contract also declares a ConsensusVote (Sorcha.Validator.Grpc.V1). Bare
// ConsensusVote means the canonical ledger type; the proto one stays Grpc.V1.ConsensusVote.
using ConsensusVote = Sorcha.Register.Models.ConsensusVote;
// The gRPC contract also declares a VoteDecision (Sorcha.Validator.Grpc.V1). Bare
// VoteDecision means the canonical ledger enum; the proto one stays Grpc.V1.VoteDecision.
using VoteDecision = Sorcha.Register.Models.VoteDecision;

namespace Sorcha.Validator.Service.Services;

/// <summary>
/// Manages distributed consensus for proposed dockets
/// </summary>
public class ConsensusEngine : IConsensusEngine
{
    private readonly IPeerServiceClient _peerClient;
    private readonly IWalletServiceClient _walletClient;
    private readonly IRegisterServiceClient _registerClient;
    private readonly Sorcha.Validator.Core.Validators.ITransactionValidator _transactionValidator;
    private readonly IValidationEngine _validationEngine;
    private readonly IValidatorRegistry _validatorRegistry;
    private readonly ConsensusConfiguration _consensusConfig;
    private readonly ValidatorConfiguration _validatorConfig;
    private readonly ILogger<ConsensusEngine> _logger;
    private readonly bool _isDevelopment;
    private readonly ConsensusSignatureVerifier _signatureVerifier;
    private readonly DocketSigningRoster _roster;
    private readonly DocketHasher _docketHasher;
    private readonly MerkleTree _merkleTree;

    public ConsensusEngine(
        IPeerServiceClient peerClient,
        IWalletServiceClient walletClient,
        IRegisterServiceClient registerClient,
        Sorcha.Validator.Core.Validators.ITransactionValidator transactionValidator,
        IValidationEngine validationEngine,
        IValidatorRegistry validatorRegistry,
        IOptions<ConsensusConfiguration> consensusConfig,
        IOptions<ValidatorConfiguration> validatorConfig,
        IHostEnvironment hostEnvironment,
        ILogger<ConsensusEngine> logger,
        ICryptoModule cryptoModule,
        IGovernanceRosterService rosterService,
        DocketHasher docketHasher,
        MerkleTree merkleTree)
    {
        _peerClient = peerClient ?? throw new ArgumentNullException(nameof(peerClient));
        _walletClient = walletClient ?? throw new ArgumentNullException(nameof(walletClient));
        _registerClient = registerClient ?? throw new ArgumentNullException(nameof(registerClient));
        _transactionValidator = transactionValidator ?? throw new ArgumentNullException(nameof(transactionValidator));
        _validationEngine = validationEngine ?? throw new ArgumentNullException(nameof(validationEngine));
        _validatorRegistry = validatorRegistry ?? throw new ArgumentNullException(nameof(validatorRegistry));
        _consensusConfig = consensusConfig?.Value ?? throw new ArgumentNullException(nameof(consensusConfig));
        _validatorConfig = validatorConfig?.Value ?? throw new ArgumentNullException(nameof(validatorConfig));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _isDevelopment = hostEnvironment?.EnvironmentName == Environments.Development;
        _signatureVerifier = new ConsensusSignatureVerifier(
            cryptoModule ?? throw new ArgumentNullException(nameof(cryptoModule)));
        _roster = new DocketSigningRoster(rosterService ?? throw new ArgumentNullException(nameof(rosterService)));
        _docketHasher = docketHasher ?? throw new ArgumentNullException(nameof(docketHasher));
        _merkleTree = merkleTree ?? throw new ArgumentNullException(nameof(merkleTree));

        if (_consensusConfig.SingleValidatorAutoApprove && !_isDevelopment)
        {
            _logger.LogWarning(
                "SingleValidatorAutoApprove is enabled but environment is {Environment} — " +
                "this setting will be IGNORED outside Development. Multi-validator consensus is required",
                hostEnvironment?.EnvironmentName);
        }
    }

    /// <summary>
    /// Opens the gRPC channel to a peer validator. A seam for the multi-validator test, which points the
    /// proposer's real client at in-process confirmers; production always uses the default.
    /// </summary>
    internal Func<string, GrpcChannel> ChannelFactory { get; set; } = endpoint => GrpcChannel.ForAddress(endpoint);

    /// <inheritdoc/>
    public async Task<ConsensusResult> AchieveConsensusAsync(
        Docket docket,
        CancellationToken cancellationToken = default)
    {
        var startTime = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();

        _logger.LogInformation(
            "Starting consensus for docket {DocketNumber} on register {RegisterId}",
            docket.DocketNumber, docket.RegisterId);

        try
        {
            // Step 1: Publish docket to peer network
            var docketData = DocketSerializer.SerializeToBytes(docket);
            await _peerClient.PublishProposedDocketAsync(docket.RegisterId, docket.DocketId, docketData, cancellationToken);
            _logger.LogDebug("Published docket {DocketNumber} to peer network", docket.DocketNumber);

            // Step 2: Query for active validators
            var validators = await _peerClient.QueryValidatorsAsync(docket.RegisterId, cancellationToken);
            _logger.LogInformation(
                "Found {ValidatorCount} active validators for register {RegisterId}",
                validators.Count, docket.RegisterId);

            if (validators.Count == 0)
            {
                if (_consensusConfig.SingleValidatorAutoApprove && _isDevelopment)
                {
                    stopwatch.Stop();
                    _logger.LogDebug(
                        "No peer validators found for register {RegisterId} — auto-approving in single-validator mode (Development only)",
                        docket.RegisterId);

                    return new ConsensusResult
                    {
                        Achieved = true,
                        Docket = docket,
                        Votes = Array.Empty<ConsensusVote>(),
                        TotalValidators = 1,
                        Duration = stopwatch.Elapsed,
                        CompletedAt = DateTimeOffset.UtcNow
                    };
                }

                _logger.LogWarning("No validators found for register {RegisterId}", docket.RegisterId);
                return new ConsensusResult
                {
                    Achieved = false,
                    Docket = docket,
                    Votes = Array.Empty<ConsensusVote>(),
                    TotalValidators = 0,
                    FailureReason = "No validators found for register",
                    Duration = stopwatch.Elapsed,
                    CompletedAt = DateTimeOffset.UtcNow
                };
            }

            // Step 3: Collect votes from validators using parallel gRPC calls
            var voteCollectionTasks = validators
                .Where(v => v.ValidatorId != _validatorConfig.ValidatorId) // Don't vote for our own docket
                .Select(v => CollectVoteFromValidatorAsync(v, docket, cancellationToken))
                .ToList();

            // Wait for all votes with timeout
            using var timeoutCts = new CancellationTokenSource((int)_consensusConfig.VoteTimeout.TotalMilliseconds);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            List<ConsensusVote?> collectedVotes;
            try
            {
                var voteResults = await Task.WhenAll(voteCollectionTasks);
                collectedVotes = voteResults.Where(v => v != null).ToList()!;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Consensus timeout after {Timeout}s for docket {DocketNumber}",
                    _consensusConfig.VoteTimeout.TotalSeconds, docket.DocketNumber);

                // Collect any votes that completed before timeout
                collectedVotes = voteCollectionTasks
                    .Where(t => t.IsCompletedSuccessfully)
                    .Select(t => t.GetAwaiter().GetResult())
                    .Where(v => v != null)
                    .ToList()!;
            }

            stopwatch.Stop();

            // Step 4: Validate votes and check for consensus
            var validVotes = await ValidateVotesAsync(collectedVotes!, docket, cancellationToken);

            // SEC-016 PR 11a review (R2): the proposer's own verified signature counts as an approval, and the
            // denominator is the on-ledger roster's active docket-signing entries — not the peer registry's
            // count, which included the proposer in the denominator but never in the numerator (so two
            // validators could never seal, and the quorum depended on peer discovery).
            var roster = await _roster.ResolveAsync(docket, cancellationToken);
            var proposerSigned = (await _signatureVerifier.VerifyAsync(
                docket.ProposerSignature?.Algorithm, docket.ProposerSignature?.PublicKey,
                docket.ProposerSignature?.SignatureValue, ConsensusSignatureVerifier.DocketDigest(docket.DocketHash),
                roster, cancellationToken)).IsValid;
            var tally = Tally(
                validVotes.Count(v => v.Decision == VoteDecision.Approve),
                proposerSigned,
                ConsensusSignatureVerifier.DocketSigners(roster).Count,
                _consensusConfig.ApprovalThreshold);

            var approvalCount = tally.Approvals;
            var totalValidators = tally.Total;
            var approvalPercentage = tally.Percentage;
            var consensusAchieved = tally.Achieved;

            _logger.LogInformation(
                "Consensus {Result} for docket {DocketNumber}: {ApprovalCount}/{TotalValidators} ({ApprovalPercentage:P2}) validators approved (threshold: {Threshold:P2})",
                consensusAchieved ? "ACHIEVED" : "FAILED",
                docket.DocketNumber,
                approvalCount,
                totalValidators,
                approvalPercentage,
                _consensusConfig.ApprovalThreshold);

            // Step 5: Report any invalid proposer behavior
            var rejectedVotes = validVotes.Where(v => v.Decision == VoteDecision.Reject).ToList();
            if (rejectedVotes.Count > totalValidators / 2)
            {
                // Majority rejected - report proposer as potentially malicious
                await _peerClient.ReportValidatorBehaviorAsync(
                    docket.ProposerValidatorId,
                    "ProposedInvalidDocket",
                    $"Docket {docket.DocketNumber} rejected by {rejectedVotes.Count}/{totalValidators} validators",
                    cancellationToken);

                _logger.LogWarning(
                    "Reported proposer {ProposerId} for invalid docket {DocketNumber}",
                    docket.ProposerValidatorId, docket.DocketNumber);
            }

            return new ConsensusResult
            {
                Achieved = consensusAchieved,
                Docket = docket,
                Votes = validVotes,
                TotalValidators = totalValidators,
                FailureReason = consensusAchieved ? null : "Insufficient validator approvals",
                Duration = stopwatch.Elapsed,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "Error during consensus for docket {DocketNumber}", docket.DocketNumber);

            return new ConsensusResult
            {
                Achieved = false,
                Docket = docket,
                Votes = Array.Empty<ConsensusVote>(),
                TotalValidators = 0,
                FailureReason = $"Consensus error: {ex.Message}",
                Duration = stopwatch.Elapsed,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
    }

    /// <inheritdoc/>
    public async Task<ConsensusVote> ValidateAndVoteAsync(
        Docket docket,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Validating docket {DocketNumber} from proposer {ProposerId}",
            docket.DocketNumber, docket.ProposerValidatorId);

        var voteId = Guid.NewGuid().ToString();
        var votedAt = DateTimeOffset.UtcNow;

        try
        {
            // Validate docket structure
            if (string.IsNullOrEmpty(docket.DocketHash))
            {
                return await CreateRejectionVoteAsync(
                    voteId, docket, "Missing docket hash", votedAt, cancellationToken);
            }

            // Validate chain linkage
            if (docket.DocketNumber > 0 && string.IsNullOrEmpty(docket.PreviousHash))
            {
                return await CreateRejectionVoteAsync(
                    voteId, docket, "Missing previous hash for non-genesis docket", votedAt, cancellationToken);
            }

            // SEC-016 PR 11a: the docket hash must be the hash of THIS docket, and its Merkle root the
            // root of THESE transactions. Without both, a valid proposer signature over the hash says
            // nothing about the transactions the confirmer is asked to approve.
            var integrityFailure = VerifyDocketIntegrity(docket);
            if (integrityFailure is not null)
            {
                return await CreateRejectionVoteAsync(voteId, docket, integrityFailure, votedAt, cancellationToken);
            }

            // Validate proposer signature — locally, against the register's roster (SEC-016 PR 11a, F8).
            var roster = await _roster.ResolveAsync(docket, cancellationToken);
            var proposerCheck = await _signatureVerifier.VerifyAsync(
                docket.ProposerSignature?.Algorithm,
                docket.ProposerSignature?.PublicKey,
                docket.ProposerSignature?.SignatureValue,
                ConsensusSignatureVerifier.DocketDigest(docket.DocketHash),
                roster,
                cancellationToken);

            if (!proposerCheck.IsValid)
            {
                _logger.LogWarning(
                    "SECURITY: proposer signature on docket {DocketNumber} of register {RegisterId} refused: {Verdict} — {Reason}",
                    docket.DocketNumber, docket.RegisterId, proposerCheck.Verdict, proposerCheck.Reason);
                return await CreateRejectionVoteAsync(
                    voteId, docket, $"Invalid proposer signature: {proposerCheck.Reason}", votedAt, cancellationToken);
            }

            // Validate previous hash exists in chain
            if (docket.DocketNumber > 0)
            {
                var previousDocket = await _registerClient.ReadDocketAsync(
                    docket.RegisterId,
                    docket.DocketNumber - 1,
                    cancellationToken);

                if (previousDocket == null)
                {
                    return await CreateRejectionVoteAsync(
                        voteId, docket, "Previous docket not found in chain", votedAt, cancellationToken);
                }

                if (previousDocket.DocketHash != docket.PreviousHash)
                {
                    return await CreateRejectionVoteAsync(
                        voteId, docket, "Previous hash mismatch", votedAt, cancellationToken);
                }
            }

            // Validate all transactions using full validation engine
            // SEC-016 PR 11a: no structural fallback. When the full engine threw, this used to approve on a
            // structural check alone — fail open, and non-deterministic, because whether the engine throws
            // (a Register or blueprint-cache outage) differs from node to node, so two validators could
            // give opposite verdicts on the same docket. An exception now propagates to the catch below
            // and the docket is rejected.
            foreach (var transaction in docket.Transactions)
            {
                var validationResult = await _validationEngine.ValidateTransactionAsync(transaction, cancellationToken);

                if (!validationResult.IsValid)
                {
                    var errors = string.Join(", ", validationResult.Errors.Select(e => e.Message));
                    return await CreateRejectionVoteAsync(
                        voteId, docket, $"Transaction {transaction.TransactionId} validation failed: {errors}",
                        votedAt, cancellationToken);
                }
            }

            // All validations passed - approve
            _logger.LogInformation("Approving docket {DocketNumber}", docket.DocketNumber);
            return await CreateApprovalVoteAsync(voteId, docket, votedAt, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating docket {DocketNumber}", docket.DocketNumber);
            return await CreateRejectionVoteAsync(
                voteId, docket, $"Validation error: {ex.Message}", votedAt, cancellationToken);
        }
    }

    /// <summary>
    /// Collects a vote from a single validator
    /// </summary>
    private async Task<ConsensusVote?> CollectVoteFromValidatorAsync(
        Sorcha.ServiceClients.Peer.ValidatorInfo validator,
        Docket docket,
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogDebug(
                "Requesting vote from validator {ValidatorId} at {Endpoint}",
                validator.ValidatorId, validator.GrpcEndpoint);

            // Create gRPC channel to peer validator
            using var channel = ChannelFactory(validator.GrpcEndpoint);
            var client = new ValidatorService.ValidatorServiceClient(channel);

            // Create vote request
            var request = new VoteRequest
            {
                DocketId = docket.DocketId,
                RegisterId = docket.RegisterId,
                DocketNumber = docket.DocketNumber,
                DocketHash = docket.DocketHash,
                PreviousHash = docket.PreviousHash ?? string.Empty,
                CreatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(docket.CreatedAt),
                ProposerValidatorId = docket.ProposerValidatorId,
                MerkleRoot = docket.MerkleRoot,
                ProposerSignature = new Sorcha.Validator.Grpc.V1.Signature
                {
                    PublicKey = Base64Url.EncodeToString(docket.ProposerSignature.PublicKey),
                    SignatureValue = Base64Url.EncodeToString(docket.ProposerSignature.SignatureValue),
                    Algorithm = docket.ProposerSignature.Algorithm
                }
            };

            // Add transactions
            foreach (var tx in docket.Transactions)
            {
                request.Transactions.Add(MapTransactionToProto(tx));
            }

            // Call RequestVote RPC with retry logic
            VoteResponse? response = null;
            for (int attempt = 0; attempt < _consensusConfig.MaxRetries; attempt++)
            {
                try
                {
                    response = await client.RequestVoteAsync(request, cancellationToken: cancellationToken);
                    break;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable && attempt < _consensusConfig.MaxRetries - 1)
                {
                    _logger.LogWarning(
                        "Validator {ValidatorId} unavailable, retrying ({Attempt}/{MaxRetries})",
                        validator.ValidatorId, attempt + 1, _consensusConfig.MaxRetries);

                    await Task.Delay(TimeSpan.FromMilliseconds(100 * Math.Pow(2, attempt)), cancellationToken);
                }
            }

            if (response == null)
            {
                _logger.LogWarning("Failed to get vote from validator {ValidatorId}", validator.ValidatorId);
                return null;
            }

            // Map response to ConsensusVote
            var vote = new ConsensusVote
            {
                VoteId = response.VoteId,
                DocketId = docket.DocketId,
                ValidatorId = response.ValidatorId,
                Decision = response.Decision switch
                {
                    Sorcha.Validator.Grpc.V1.VoteDecision.Approve => VoteDecision.Approve,
                    Sorcha.Validator.Grpc.V1.VoteDecision.Reject => VoteDecision.Reject,
                    _ => VoteDecision.Reject
                },
                RejectionReason = response.Decision == Sorcha.Validator.Grpc.V1.VoteDecision.Reject ? response.RejectionReason : null,
                VotedAt = response.VotedAt.ToDateTimeOffset(),
                ValidatorSignature = new RegisterSignature
                {
                    PublicKey = Base64Url.DecodeFromChars(response.ValidatorSignature.PublicKey),
                    SignatureValue = Base64Url.DecodeFromChars(response.ValidatorSignature.SignatureValue),
                    Algorithm = response.ValidatorSignature.Algorithm,
                    SignedAt = response.VotedAt.ToDateTimeOffset()
                },
                DocketHash = docket.DocketHash
            };

            _logger.LogDebug(
                "Received {Decision} vote from validator {ValidatorId}",
                vote.Decision, validator.ValidatorId);

            return vote;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error collecting vote from validator {ValidatorId}", validator.ValidatorId);
            return null;
        }
    }

    /// <summary>The outcome of counting a docket's approvals against its roster.</summary>
    internal readonly record struct ConsensusTally(int Approvals, int Total, double Percentage, bool Achieved);

    /// <summary>
    /// Counts approvals (SEC-016 PR 11a review, R2): confirmers' verified approvals plus the proposer's own verified
    /// signature, over the roster's active docket-signing entries. Achieved when the share exceeds the threshold.
    /// No roster ⇒ not achieved.
    /// </summary>
    internal static ConsensusTally Tally(int confirmingApprovals, bool proposerSigned, int rosterSigners, double threshold)
    {
        var approvals = confirmingApprovals + (proposerSigned ? 1 : 0);
        if (rosterSigners <= 0)
            return new ConsensusTally(approvals, 0, 0, false);

        var percentage = (double)Math.Min(approvals, rosterSigners) / rosterSigners;
        return new ConsensusTally(approvals, rosterSigners, percentage, percentage > threshold);
    }

    /// <summary>
    /// Validates collected votes (signature verification, double-vote detection)
    /// </summary>
    internal async Task<List<ConsensusVote>> ValidateVotesAsync(
        List<ConsensusVote> votes,
        Docket docket,
        CancellationToken cancellationToken)
    {
        var validVotes = new List<ConsensusVote>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var roster = await _roster.ResolveAsync(docket, cancellationToken);

        foreach (var vote in votes)
        {
            // SEC-016 PR 11a review (P7): no dedupe or "double vote" report on the CLAIMED validator id. The id
            // is the responder's claim; a Byzantine B signing with its own key could claim C's id, displace C's
            // genuine vote and get C reported. Votes are deduplicated on the signing KEY below, and a second
            // vote by one key is attributed to that key's roster entry.

            // SEC-AUDIT 4.1: Verify voter is a registered, Active validator
            var registeredValidator = await _validatorRegistry.GetValidatorAsync(
                docket.RegisterId, vote.ValidatorId, cancellationToken);

            if (registeredValidator == null)
            {
                _logger.LogWarning(
                    "SECURITY: Vote rejected from unregistered validator {ValidatorId} on docket {DocketNumber}",
                    vote.ValidatorId, docket.DocketNumber);
                continue;
            }

            if (registeredValidator.Status != Interfaces.ValidatorStatus.Active)
            {
                _logger.LogWarning(
                    "SECURITY: Vote rejected from non-Active validator {ValidatorId} (status: {Status}) on docket {DocketNumber}",
                    vote.ValidatorId, registeredValidator.Status, docket.DocketNumber);
                continue;
            }

            // SEC-016 PR 11a (design §4.4-4.6): the vote key must be an active docket-signing key on the
            // register's ON-LEDGER roster, under the algorithm the roster records, and the signature must
            // verify locally. This replaces a comparison against the validator REGISTRY's PublicKey —
            // which AutoRegisterValidatorAsync fills with the system wallet ADDRESS, so it could never
            // match a key — and a Wallet /verify call that could never succeed (research F8).
            if (!string.Equals(vote.DocketHash, docket.DocketHash, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "SECURITY: Vote from validator {ValidatorId} names docket hash {VoteHash}, not {DocketHash}",
                    vote.ValidatorId, vote.DocketHash, docket.DocketHash);
                continue;
            }

            // SEC-016 PR 11b: the vote signs a domain-separated digest binding the register, the docket, the
            // DECISION and the voter's claimed id — never the bare docket hash a proposer signs.
            var voteCheck = await _signatureVerifier.VerifyAsync(
                vote.ValidatorSignature?.Algorithm,
                vote.ValidatorSignature?.PublicKey,
                vote.ValidatorSignature?.SignatureValue,
                VoteSigningHelper.VoteDigest(
                    docket.RegisterId, docket.DocketHash, vote.Decision == VoteDecision.Approve, vote.ValidatorId),
                roster,
                cancellationToken);

            if (!voteCheck.IsValid)
            {
                _logger.LogWarning(
                    "SECURITY: Vote from validator {ValidatorId} on docket {DocketNumber} refused: {Verdict} — {Reason}",
                    vote.ValidatorId, docket.DocketNumber, voteCheck.Verdict, voteCheck.Reason);

                if (voteCheck.Verdict is ConsensusSignatureVerdict.NotOnRoster
                    or ConsensusSignatureVerdict.AlgorithmDisagreesWithRoster)
                {
                    await _peerClient.ReportValidatorBehaviorAsync(
                        vote.ValidatorId,
                        "KeyMismatch",
                        $"Vote key is not an authorised docket-signing key on docket {docket.DocketNumber}: {voteCheck.Reason}",
                        cancellationToken);
                }

                continue;
            }

            // R3: the proposer's own key. Its signature is already on the docket and is counted once, as the
            // proposer's approval; a "vote" by the same key is not a second one.
            if (docket.ProposerSignature?.PublicKey is { Length: > 0 } proposerKey
                && GovernanceKeyMatcher.Matches(proposerKey, vote.ValidatorSignature!.PublicKey))
            {
                _logger.LogWarning(
                    "SECURITY: A vote on docket {DocketNumber} is signed by the proposer's own key; not counted",
                    docket.DocketNumber);
                continue;
            }

            // One vote per roster KEY, not per claimed validator id: a single key must not be counted
            // twice by voting under two names. Attributed to the key's roster entry, never the claim.
            if (!seenKeys.Add(Convert.ToBase64String(vote.ValidatorSignature!.PublicKey)))
            {
                _logger.LogWarning(
                    "SECURITY: Second vote from docket-signing key of roster entry {RosterValidatorId} on docket {DocketNumber} ignored",
                    voteCheck.RosterEntry?.ValidatorId, docket.DocketNumber);

                await _peerClient.ReportValidatorBehaviorAsync(
                    voteCheck.RosterEntry?.ValidatorId ?? "unknown",
                    "DoubleVote",
                    $"One docket-signing key cast multiple votes on docket {docket.DocketNumber}",
                    cancellationToken);
                continue;
            }

            validVotes.Add(vote);
        }

        return validVotes;
    }

    /// <summary>
    /// Signs this validator's vote on <paramref name="docket"/> with its <c>sorcha:docket-signing</c> key — the
    /// key the roster holds — over <see cref="VoteSigningHelper.VoteDigest"/> (SEC-016 PR 11b, design D4). Votes
    /// used to be signed with the system wallet's PRIMARY key over the bare docket hash, which no roster holds.
    /// </summary>
    private async Task<WalletSignResult> SignVoteAsync(Docket docket, bool approved, CancellationToken cancellationToken)
    {
        var systemWalletAddress = _validatorConfig.SystemWalletAddress;
        if (string.IsNullOrEmpty(systemWalletAddress))
        {
            systemWalletAddress = await _walletClient.CreateOrRetrieveSystemWalletAsync(
                _validatorConfig.ValidatorId, cancellationToken);
        }

        return await _walletClient.SignTransactionAsync(
            systemWalletAddress,
            VoteSigningHelper.VoteDigest(docket.RegisterId, docket.DocketHash, approved, _validatorConfig.ValidatorId),
            derivationPath: SorchaDerivationPaths.DocketSigning,
            isPreHashed: true,
            cancellationToken);
    }

    /// <summary>
    /// Creates an approval vote
    /// </summary>
    private async Task<ConsensusVote> CreateApprovalVoteAsync(
        string voteId,
        Docket docket,
        DateTimeOffset votedAt,
        CancellationToken cancellationToken)
    {
        var signResult = await SignVoteAsync(docket, approved: true, cancellationToken);

        return new ConsensusVote
        {
            VoteId = voteId,
            DocketId = docket.DocketId,
            ValidatorId = _validatorConfig.ValidatorId,
            Decision = VoteDecision.Approve,
            VotedAt = votedAt,
            ValidatorSignature = new RegisterSignature
            {
                PublicKey = signResult.PublicKey,
                SignatureValue = signResult.Signature,
                Algorithm = signResult.Algorithm,
                SignedAt = votedAt
            },
            DocketHash = docket.DocketHash
        };
    }

    /// <summary>
    /// Creates a rejection vote
    /// </summary>
    private async Task<ConsensusVote> CreateRejectionVoteAsync(
        string voteId,
        Docket docket,
        string reason,
        DateTimeOffset votedAt,
        CancellationToken cancellationToken)
    {
        var signResult = await SignVoteAsync(docket, approved: false, cancellationToken);

        return new ConsensusVote
        {
            VoteId = voteId,
            DocketId = docket.DocketId,
            ValidatorId = _validatorConfig.ValidatorId,
            Decision = VoteDecision.Reject,
            RejectionReason = reason,
            VotedAt = votedAt,
            ValidatorSignature = new RegisterSignature
            {
                PublicKey = signResult.PublicKey,
                SignatureValue = signResult.Signature,
                Algorithm = signResult.Algorithm,
                SignedAt = votedAt
            },
            DocketHash = docket.DocketHash
        };
    }

    /// <summary>
    /// Recomputes the docket's Merkle root from its transactions and its hash from its header. Null when
    /// both match; otherwise the rejection reason.
    /// </summary>
    internal string? VerifyDocketIntegrity(Docket docket)
    {
        var leaves = docket.Transactions
            .Select(tx => _docketHasher.ComputeTransactionHash(tx.TransactionId, tx.PayloadHash, tx.CreatedAt))
            .ToList();
        var merkleRoot = _merkleTree.ComputeMerkleRoot(leaves);
        if (!string.Equals(merkleRoot, docket.MerkleRoot, StringComparison.OrdinalIgnoreCase))
            return "Merkle root does not match the docket's transactions";

        var docketHash = _docketHasher.ComputeDocketHash(
            docket.RegisterId, docket.DocketNumber, docket.PreviousHash, docket.MerkleRoot, docket.CreatedAt);
        if (!string.Equals(docketHash, docket.DocketHash, StringComparison.OrdinalIgnoreCase))
            return "Docket hash does not match the docket header";

        return null;
    }

    /// <summary>
    /// Maps domain Transaction to protobuf Transaction
    /// </summary>
    internal static Sorcha.Validator.Grpc.V1.Transaction MapTransactionToProto(Models.Transaction transaction)
    {
        var protoTx = new Sorcha.Validator.Grpc.V1.Transaction
        {
            TransactionId = transaction.TransactionId,
            RegisterId = transaction.RegisterId,
            BlueprintId = transaction.BlueprintId,
            ActionId = transaction.ActionId ?? string.Empty,
            PayloadJson = transaction.PayloadJson ?? string.Empty,
            CreatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(transaction.CreatedAt),
            PayloadHash = transaction.PayloadHash,
            Priority = transaction.Priority switch
            {
                Models.TransactionPriority.High => Sorcha.Validator.Grpc.V1.TransactionPriority.High,
                Models.TransactionPriority.Normal => Sorcha.Validator.Grpc.V1.TransactionPriority.Normal,
                Models.TransactionPriority.Low => Sorcha.Validator.Grpc.V1.TransactionPriority.Low,
                _ => Sorcha.Validator.Grpc.V1.TransactionPriority.Unspecified
            }
        };

        if (transaction.ExpiresAt.HasValue)
        {
            protoTx.ExpiresAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(transaction.ExpiresAt.Value);
        }

        // SEC-016 PR 11c: what the confirmer's engine needs to apply the same rules the proposer applied.
        protoTx.SequenceNumber = transaction.SequenceNumber;
        protoTx.PreviousTransactionId = transaction.PreviousTransactionId ?? string.Empty;
        if (transaction.RecipientsWallets is { Count: > 0 } recipients)
        {
            protoTx.RecipientsWallets.Add(recipients);
        }

        foreach (var sig in transaction.Signatures)
        {
            protoTx.Signatures.Add(new Sorcha.Validator.Grpc.V1.Signature
            {
                PublicKey = Base64Url.EncodeToString(sig.PublicKey),
                SignatureValue = Base64Url.EncodeToString(sig.SignatureValue),
                Algorithm = sig.Algorithm,
                // SEC-016 PR 10e: confirmers must see the same signer claim the proposer validated.
                SignedBy = sig.SignedBy ?? string.Empty
            });
        }

        foreach (var kvp in transaction.Metadata)
        {
            protoTx.Metadata.Add(kvp.Key, kvp.Value);
        }

        return protoTx;
    }
}
