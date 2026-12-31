// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Sorcha.McpServer.Infrastructure;
using Sorcha.McpServer.Services;
using Sorcha.ServiceClients.Configuration;

namespace Sorcha.McpServer.Tools.Participant;

/// <summary>
/// Participant tool for signing data with the wallet.
/// <para>
/// Spec 139 T029: this tool is intentionally <b>not</b> decorated with
/// <c>[McpServerToolType]</c>, so the assembly tool scan does not discover or register it and
/// it is fully absent from the served MCP surface (and from the advertised manifest catalogue).
/// Direct signing is a high-risk operation that returns in a dedicated, security-reviewed wave;
/// it was already excluded from <see cref="Services.ToolEntitlements"/> (US2). The class is kept
/// intact (compiles, unit-tested) so that wave can re-enable it by restoring the attribute.
/// </para>
/// </summary>
public sealed class WalletSignTool
{
    private readonly IMcpAuthorizationService _authService;
    private readonly IMcpErrorHandler _errorHandler;
    private readonly IServiceAvailabilityTracker _availabilityTracker;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WalletSignTool> _logger;
    private readonly string _walletServiceEndpoint;

    public WalletSignTool(
        IMcpAuthorizationService authService,
        IMcpErrorHandler errorHandler,
        IServiceAvailabilityTracker availabilityTracker,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<WalletSignTool> logger)
    {
        _authService = authService;
        _errorHandler = errorHandler;
        _availabilityTracker = availabilityTracker;
        _httpClientFactory = httpClientFactory;
        _logger = logger;

        _walletServiceEndpoint = SorchaServiceAddresses.TryResolve(configuration, SorchaService.Wallet) ?? "http://localhost:5001";
    }

    /// <summary>
    /// Signs data with the user's wallet.
    /// </summary>
    /// <param name="dataToSign">The data to sign (can be a message or JSON).</param>
    /// <param name="addressIndex">The address index to use for signing (default: 0 for primary).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The signature.</returns>
    [McpServerTool(Name = "sorcha_wallet_sign")]
    [Description("Produce a cryptographic signature over the supplied bytes or JSON using the participant's wallet key at the chosen address index, returning the signature plus the public key needed to verify it. The signature is what makes a participant's act non-repudiable on the Sorcha register. Call this when an agent needs a detached signature for an out-of-band proof, identity challenge, or pre-built submission envelope; prefer sorcha_action_submit rather than this tool when the goal is to complete a normal action — submit signs implicitly as part of the workflow and avoids manual signature handling.")]
    public async Task<WalletSignResult> SignDataAsync(
        [Description("The data to sign (message or JSON)")] string dataToSign,
        [Description("Address index to use for signing (default: 0 for primary)")] int addressIndex = 0,
        CancellationToken cancellationToken = default)
    {
        // Authorization check
        if (!_authService.CanInvokeTool("sorcha_wallet_sign"))
        {
            return new WalletSignResult
            {
                Status = "Unauthorized",
                Message = "Access denied. This tool is not currently enabled for any caller (deferred to a dedicated security-reviewed wave — use sorcha_action_submit for signed workflow actions).",
                CheckedAt = DateTimeOffset.UtcNow
            };
        }

        // Validate input
        if (string.IsNullOrWhiteSpace(dataToSign))
        {
            return new WalletSignResult
            {
                Status = "Error",
                Message = "Data to sign is required.",
                CheckedAt = DateTimeOffset.UtcNow
            };
        }

        if (addressIndex < 0)
        {
            return new WalletSignResult
            {
                Status = "Error",
                Message = "Address index must be 0 or greater.",
                CheckedAt = DateTimeOffset.UtcNow
            };
        }

        // Check service availability
        if (!_availabilityTracker.IsServiceAvailable("Wallet"))
        {
            return new WalletSignResult
            {
                Status = "Unavailable",
                Message = "Wallet service is currently unavailable. Please try again later.",
                CheckedAt = DateTimeOffset.UtcNow
            };
        }

        _logger.LogInformation("Signing data with address index {AddressIndex}", addressIndex);

        var stopwatch = Stopwatch.StartNew();

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);

            var url = $"{_walletServiceEndpoint.TrimEnd('/')}/api/wallet/sign";

            var requestBody = JsonSerializer.Serialize(new
            {
                data = dataToSign,
                addressIndex
            });

            var content = new StringContent(requestBody, Encoding.UTF8, "application/json");
            var response = await client.PostAsync(url, content, cancellationToken);

            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning("Wallet sign request failed: HTTP {StatusCode} - {Error}", response.StatusCode, errorContent);

                _availabilityTracker.RecordSuccess("Wallet");

                try
                {
                    var errorResponse = JsonSerializer.Deserialize<ErrorResponse>(errorContent, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

                    return new WalletSignResult
                    {
                        Status = "Error",
                        Message = errorResponse?.Error ?? "Signing failed.",
                        CheckedAt = DateTimeOffset.UtcNow,
                        ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds
                    };
                }
                catch (JsonException)
                {
                    return new WalletSignResult
                    {
                        Status = "Error",
                        Message = $"Signing request failed with status {(int)response.StatusCode}.",
                        CheckedAt = DateTimeOffset.UtcNow,
                        ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds
                    };
                }
            }

            // Record success
            _availabilityTracker.RecordSuccess("Wallet");

            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
            var result = JsonSerializer.Deserialize<SignResponse>(responseContent, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (result == null)
            {
                return new WalletSignResult
                {
                    Status = "Error",
                    Message = "Failed to parse sign response.",
                    CheckedAt = DateTimeOffset.UtcNow,
                    ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds
                };
            }

            // SEC-016: the wallet reports which algorithm signed. Absent is an error, never Ed25519:
            // a guessed label is how every non-Ed25519 signature used to be mislabelled.
            if (string.IsNullOrWhiteSpace(result.Algorithm))
            {
                _logger.LogWarning("Wallet sign response carried no algorithm; refusing to guess one");
                return new WalletSignResult
                {
                    Status = "Error",
                    Message = "The wallet service did not report the signing algorithm, so the signature cannot be labelled.",
                    CheckedAt = DateTimeOffset.UtcNow,
                    ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds
                };
            }

            _logger.LogInformation(
                "Data signed successfully in {ElapsedMs}ms",
                stopwatch.ElapsedMilliseconds);

            return new WalletSignResult
            {
                Status = "Success",
                Message = "Data signed successfully.",
                CheckedAt = DateTimeOffset.UtcNow,
                ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds,
                Signature = result.Signature ?? "",
                SignatureFormat = result.SignatureFormat ?? "Base64",
                Algorithm = result.Algorithm,
                SignerAddress = result.SignerAddress ?? ""
            };
        }
        catch (TaskCanceledException)
        {
            stopwatch.Stop();
            _availabilityTracker.RecordFailure("Wallet");

            return new WalletSignResult
            {
                Status = "Timeout",
                Message = "Request to wallet service timed out.",
                CheckedAt = DateTimeOffset.UtcNow,
                ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (HttpRequestException ex)
        {
            stopwatch.Stop();
            _availabilityTracker.RecordFailure("Wallet", ex);

            return new WalletSignResult
            {
                Status = "Error",
                Message = $"Failed to connect to wallet service: {ex.Message}",
                CheckedAt = DateTimeOffset.UtcNow,
                ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _availabilityTracker.RecordFailure("Wallet", ex);

            _logger.LogError(ex, "Unexpected error signing data");

            return new WalletSignResult
            {
                Status = "Error",
                Message = "An unexpected error occurred while signing data.",
                CheckedAt = DateTimeOffset.UtcNow,
                ResponseTimeMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
    }

    // Internal response models
    private sealed class SignResponse
    {
        public string? Signature { get; set; }
        public string? SignatureFormat { get; set; }
        public string? Algorithm { get; set; }
        public string? SignerAddress { get; set; }
    }

    private sealed class ErrorResponse
    {
        public string? Error { get; set; }
    }
}

/// <summary>
/// Result of signing data.
/// </summary>
public sealed record WalletSignResult
{
    /// <summary>
    /// Operation status: Success, Error, Unavailable, Timeout, or Unauthorized.
    /// </summary>
    public required string Status { get; init; }

    /// <summary>
    /// Human-readable message about the operation result.
    /// </summary>
    public required string Message { get; init; }

    /// <summary>
    /// When the operation was performed.
    /// </summary>
    public required DateTimeOffset CheckedAt { get; init; }

    /// <summary>
    /// Response time in milliseconds.
    /// </summary>
    public int ResponseTimeMs { get; init; }

    /// <summary>
    /// The signature (base64 encoded).
    /// </summary>
    public string Signature { get; init; } = "";

    /// <summary>
    /// The signature format (Base64, Hex).
    /// </summary>
    public string SignatureFormat { get; init; } = "Base64";

    /// <summary>
    /// The algorithm used for signing, as the wallet reported it. Empty when the operation failed.
    /// </summary>
    public string Algorithm { get; init; } = "";

    /// <summary>
    /// The address that created the signature.
    /// </summary>
    public string SignerAddress { get; init; } = "";
}
