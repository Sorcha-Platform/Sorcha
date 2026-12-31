// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sorcha.Register.Models;

/// <summary>
/// Represents a register control record with cryptographic attestations
/// establishing administrative control and ownership of a register.
/// </summary>
/// <remarks>
/// The control record is stored in the genesis transaction and provides
/// an immutable audit trail of who created and controls the register.
/// All attestations must be cryptographically signed by the subject's wallet.
/// </remarks>
public class RegisterControlRecord
{
    /// <summary>
    /// Unique register identifier (GUID without hyphens)
    /// </summary>
    [Required]
    [StringLength(32, MinimumLength = 32)]
    [RegularExpression("^[a-f0-9]{32}$", ErrorMessage = "Register ID must be a 32-character hex string")]
    [JsonPropertyName("registerId")]
    public string RegisterId { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable register name
    /// </summary>
    [Required]
    [StringLength(38, MinimumLength = 1)]
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Purpose and scope of the register
    /// </summary>
    [StringLength(500)]
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>
    /// ISO 8601 creation timestamp (UTC)
    /// </summary>
    [Required]
    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Cryptographic attestations of administrative roles
    /// </summary>
    [Required]
    [MinLength(1, ErrorMessage = "At least one attestation (owner) is required")]
    [MaxLength(25, ErrorMessage = "Maximum 25 attestations allowed")]
    [JsonPropertyName("attestations")]
    public List<RegisterAttestation> Attestations { get; set; } = new();

    /// <summary>
    /// Cryptographic policy governing which algorithms are accepted on this register.
    /// Null for backward compatibility with pre-PQC registers (defaults apply).
    /// </summary>
    [JsonPropertyName("cryptoPolicy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CryptoPolicy? CryptoPolicy { get; set; }

    /// <summary>
    /// Operational policy governing validators, consensus, governance, and leader election.
    /// Null for backward compatibility with pre-feature registers (defaults apply at read time).
    /// </summary>
    [JsonPropertyName("registerPolicy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RegisterPolicy? RegisterPolicy { get; set; }

    /// <summary>
    /// Routing-decision governance policy (Feature 145): the minimum attestation strength the
    /// register requires on a carried <see cref="RoutingDecision"/> before its sealing validator
    /// will accept it. Sibling of <see cref="CryptoPolicy"/>. Null defaults to
    /// <see cref="AttestationKind.SenderSigned"/> (the v1 baseline). A register can govern itself
    /// up to <see cref="AttestationKind.ValidatorReEvaluated"/> / <see cref="AttestationKind.Proof"/>,
    /// but those strengths are not yet implemented and the validator refuses them in v1
    /// (<c>VAL_ROUTING_002</c>).
    /// </summary>
    [JsonPropertyName("routingAttestation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AttestationKind? RoutingAttestation { get; set; }

    /// <summary>
    /// Authorized validator signing keys and threshold parameters.
    /// Declares which validators are authorized to sign dockets for this register.
    /// Null for backward compatibility with pre-086 registers only (preproduction, clean break).
    /// </summary>
    [JsonPropertyName("validators")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ValidatorRoster? Validators { get; set; }

    /// <summary>
    /// Additional register metadata (tags, category, etc.)
    /// </summary>
    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }

    /// <summary>
    /// A field-for-field copy of this record, including every property.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Exists so a caller that changes <b>one</b> aspect of a control record cannot silently drop the
    /// rest. <c>GovernanceRosterService.ApplyOperation</c> rebuilt the record with an object
    /// initializer naming six of the ten properties, so every enacted Add, Remove and Transfer
    /// discarded <see cref="CryptoPolicy"/>, <see cref="RegisterPolicy"/>,
    /// <see cref="RoutingAttestation"/> and <see cref="Validators"/> — and because
    /// <c>GetCurrentRosterAsync</c> takes the newest roster-bearing payload wholesale, they did not
    /// come back. A register configured for <c>Unanimous</c> quorum quietly reverted to the
    /// <c>StrictMajority</c> default on its first governance change.
    /// </para>
    /// <para>
    /// The point of cloning rather than re-listing is that a property added to this type is carried
    /// forward on the day it is added. A hand-written list rots in the same direction as the bug it
    /// replaced.
    /// </para>
    /// <para>
    /// Shallow by design: the nested policy sections are treated as immutable snapshots and shared,
    /// which is what the previous code did with <see cref="Metadata"/>. Replace the whole section
    /// rather than mutating one in place.
    /// </para>
    /// </remarks>
    public RegisterControlRecord ShallowCopy() => (RegisterControlRecord)MemberwiseClone();

    /// <summary>
    /// Validates that at least one owner attestation exists
    /// </summary>
    public bool HasOwnerAttestation()
    {
        return Attestations.Any(a => a.Role == RegisterRole.Owner);
    }

    /// <summary>
    /// Gets all subjects with a specific role
    /// </summary>
    public IEnumerable<string> GetSubjectsWithRole(RegisterRole role)
    {
        return Attestations
            .Where(a => a.Role == role)
            .Select(a => a.Subject);
    }

    /// <summary>
    /// Gets all voting members (Owner + Admin roles only)
    /// </summary>
    public IEnumerable<RegisterAttestation> GetVotingMembers()
    {
        return Attestations.Where(a => a.Role is RegisterRole.Owner or RegisterRole.Admin);
    }

    /// <summary>
    /// Calculates the quorum threshold for the voting pool using the specified formula.
    /// </summary>
    /// <param name="excludeDid">Optional DID to exclude from the voting pool (e.g., removal target)</param>
    /// <param name="formula">Quorum formula to apply (defaults to StrictMajority for backward compatibility)</param>
    /// <returns>The number of approvals required for quorum</returns>
    public int GetQuorumThreshold(string? excludeDid = null, QuorumFormula formula = QuorumFormula.StrictMajority)
    {
        var votingMembers = GetVotingMembers();
        if (excludeDid is not null)
        {
            votingMembers = votingMembers.Where(a => a.Subject != excludeDid);
        }

        var m = votingMembers.Count();
        return CalculateQuorum(m, formula);
    }

    /// <summary>
    /// Calculates the quorum threshold for a given voting pool size and formula.
    /// </summary>
    /// <param name="votingPoolSize">Number of eligible voting members</param>
    /// <param name="formula">Quorum formula to apply</param>
    /// <returns>The number of approvals required for quorum (minimum 1)</returns>
    public static int CalculateQuorum(int votingPoolSize, QuorumFormula formula)
    {
        if (votingPoolSize <= 0) return 1;

        return formula switch
        {
            QuorumFormula.StrictMajority => (votingPoolSize / 2) + 1,
            QuorumFormula.Supermajority => ((2 * votingPoolSize) / 3) + 1,
            QuorumFormula.Unanimous => votingPoolSize,
            _ => (votingPoolSize / 2) + 1
        };
    }
}

/// <summary>
/// Cryptographic attestation of an administrative role in a register
/// </summary>
public class RegisterAttestation
{
    /// <summary>
    /// Administrative role being attested
    /// </summary>
    [Required]
    [JsonPropertyName("role")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RegisterRole Role { get; set; }

    /// <summary>
    /// DID or user identifier (e.g., did:sorcha:user-123)
    /// </summary>
    [Required]
    [StringLength(255)]
    [JsonPropertyName("subject")]
    public string Subject { get; set; } = string.Empty;

    /// <summary>
    /// Base64-encoded public key for verification
    /// </summary>
    [Required]
    [JsonPropertyName("publicKey")]
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>
    /// Cryptographic signature of the control record hash
    /// </summary>
    [Required]
    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;

    /// <summary>
    /// Signature algorithm used
    /// </summary>
    [Required]
    [JsonPropertyName("algorithm")]
    public SignatureAlgorithm Algorithm { get; set; }

    /// <summary>
    /// When this role was granted (UTC)
    /// </summary>
    [Required]
    [JsonPropertyName("grantedAt")]
    public DateTimeOffset GrantedAt { get; set; }
}

/// <summary>
/// Administrative roles within a register
/// </summary>
public enum RegisterRole
{
    /// <summary>
    /// Full ownership and control (can add/remove admins)
    /// </summary>
    Owner,

    /// <summary>
    /// Administrative access (can manage register settings)
    /// </summary>
    Admin,

    /// <summary>
    /// Audit access (read-only, full history access)
    /// </summary>
    Auditor,

    /// <summary>
    /// Blueprint design access (can modify workflows)
    /// </summary>
    Designer
}

/// <summary>
/// Cryptographic signature algorithms supported
/// </summary>
[JsonConverter(typeof(SignatureAlgorithmConverter))]
public enum SignatureAlgorithm
{
    /// <summary>
    /// Edwards-curve Digital Signature Algorithm (ED25519)
    /// </summary>
    ED25519,

    /// <summary>
    /// NIST P-256 (secp256r1) elliptic curve
    /// </summary>
    NISTP256,

    /// <summary>
    /// RSA with 4096-bit keys
    /// </summary>
    RSA4096,

    /// <summary>
    /// ML-DSA-65 (FIPS 204) — lattice-based post-quantum signature
    /// </summary>
    ML_DSA_65,

    /// <summary>
    /// SLH-DSA-128s (FIPS 205) — hash-based post-quantum signature
    /// </summary>
    SLH_DSA_128s

    // SLH-DSA-192s is deliberately NOT a member yet (SEC-016 PR 1b). The member set is mirrored as
    // an enum in the register-governance-v1 system blueprint's approval schema, so appending one
    // changes that blueprint's canonical bytes and needs an operator publish (Feature 197). When it
    // is added, APPEND it: the ordinal is persisted.
}

/// <summary>
/// JSON converter for <see cref="SignatureAlgorithm"/>. Fails closed on read (SEC-016 PR 1b).
/// </summary>
/// <remarks>
/// <para>
/// Read accepts exactly two spellings per member, case-insensitively: the member name
/// (<c>ML_DSA_65</c>, what <see cref="Write"/> emits and what ledgers hold) and the same name with
/// underscores as hyphens (<c>ML-DSA-65</c>, the wallet service's naming). Anything else is a
/// <see cref="JsonException"/>: numeric strings (<c>"0"</c> used to read as ED25519, and <c>"16"</c>
/// as an undefined value), padded input, mixed separators (<c>ML-DSA_65</c>), comma lists, unknown
/// names and non-string tokens. Both spellings resolve in <c>AlgorithmRegistry</c> to the matching
/// network; <c>Sorcha.Cryptography.Tests</c> pins that join, since this leaf project cannot
/// reference the registry without pulling native crypto packages into the wallet PWA.
/// </para>
/// <para>
/// Write is unchanged: <c>value.ToString()</c>, so the canonical bytes of every existing payload stay
/// the same.
/// </para>
/// </remarks>
public class SignatureAlgorithmConverter : JsonConverter<SignatureAlgorithm>
{
    private static readonly Dictionary<string, SignatureAlgorithm> ByName = BuildNameIndex();

    /// <inheritdoc />
    public override SignatureAlgorithm Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"SignatureAlgorithm must be a JSON string, not {reader.TokenType}.");

        var value = reader.GetString();
        if (string.IsNullOrEmpty(value))
            throw new JsonException("SignatureAlgorithm value cannot be null or empty.");

        if (ByName.TryGetValue(value, out var result))
            return result;

        throw new JsonException($"Unable to convert \"{value}\" to SignatureAlgorithm.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, SignatureAlgorithm value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }

    private static Dictionary<string, SignatureAlgorithm> BuildNameIndex()
    {
        var index = new Dictionary<string, SignatureAlgorithm>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in Enum.GetValues<SignatureAlgorithm>())
        {
            var name = member.ToString();
            index.Add(name, member);
            index.TryAdd(name.Replace('_', '-'), member);
        }

        return index;
    }
}
