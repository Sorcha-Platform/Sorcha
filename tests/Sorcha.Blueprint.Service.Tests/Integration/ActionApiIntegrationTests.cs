// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sorcha.Blueprint.Service.Models.Requests;
using Sorcha.Blueprint.Service.Models.Responses;
using BlueprintModel = Sorcha.Blueprint.Models.Blueprint;
using ActionModel = Sorcha.Blueprint.Models.Action;
using ParticipantModel = Sorcha.Blueprint.Models.Participant;

using Microsoft.Extensions.DependencyInjection;

using Sorcha.Blueprint.Service.Models;

using Sorcha.Blueprint.Service.Storage;

namespace Sorcha.Blueprint.Service.Tests.Integration;

/// <summary>
/// Integration tests for Action API endpoints (Sprint 4)
/// </summary>
public class ActionApiIntegrationTests : IClassFixture<BlueprintServiceWebApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly BlueprintServiceWebApplicationFactory _factory;

    public ActionApiIntegrationTests(BlueprintServiceWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    #region GET /api/actions/{wallet}/{register}/blueprints

    [Fact]
    public async Task GetAvailableBlueprints_WithPublishedBlueprints_ReturnsBlueprints()
    {
        // Arrange — the caller must own the wallet in the path (#1213). The test principal owns
        // TestOwnedWalletAddress via the factory's owner-keyed wallet mock.
        var wallet = BlueprintServiceWebApplicationFactory.TestOwnedWalletAddress;
        var register = "test-register-001";

        // Create and publish a blueprint via the API
        var blueprint = CreateTestBlueprint();
        var createResponse = await _client.PostAsJsonAsync("/api/blueprints", blueprint);
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintModel>();

        // Publish the blueprint to the specific register
        var publishContent = JsonContent.Create(new { registerId = register });
        var publishResponse = await _client.PostAsync($"/api/blueprints/{created!.Id}/publish", publishContent);
        publishResponse.EnsureSuccessStatusCode();

        // Act
        var response = await _client.GetAsync($"/api/actions/{wallet}/{register}/blueprints");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<AvailableBlueprintsResponse>();
        result.Should().NotBeNull();
        result!.WalletAddress.Should().Be(wallet);
        result.RegisterAddress.Should().Be(register);
        result.Blueprints.Should().NotBeEmpty();
        result.Blueprints.Should().Contain(b => b.BlueprintId == created.Id);
        result.Blueprints.First().AvailableActions.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetAvailableBlueprints_WithDifferentWalletRegister_ReturnsValidResponse()
    {
        // Arrange - different register; caller must still own the wallet in the path (#1213).
        var wallet = BlueprintServiceWebApplicationFactory.TestOwnedWalletAddress;
        var register = "test-register-002";

        // Act
        var response = await _client.GetAsync($"/api/actions/{wallet}/{register}/blueprints");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<AvailableBlueprintsResponse>();
        result.Should().NotBeNull();
        result!.WalletAddress.Should().Be(wallet);
        result.RegisterAddress.Should().Be(register);
        // Note: Blueprints may not be empty due to test isolation
        // (other tests may have published blueprints)
        result.Blueprints.Should().NotBeNull();
    }

    #endregion

    #region POST /api/actions (Submit Action)

    [Fact]
    public async Task SubmitAction_OnARegisterThatWrapsPostQuantumOnly_IsRefused_AndNothingIsSubmitted()
    {
        // SEC-016 PR 9 review: this legacy path wraps to the recipients' classical signing keys (Wallet
        // /encrypt), so it runs only on a DevMode register or one whose policy opts in.
        var blueprint = await CreateAndPublishBlueprint();
        await SeedInstanceAsync("instance-pqc-only", blueprint.Id, BlueprintServiceWebApplicationFactory.PqcOnlyRegisterId);

        var response = await _client.PostAsJsonAsync("/api/actions", new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            InstanceId = "instance-pqc-only",
            ActionId = "1",
            SenderWallet = "wallet-applicant",
            RegisterAddress = BlueprintServiceWebApplicationFactory.PqcOnlyRegisterId,
            PayloadData = new Dictionary<string, object> { ["loanAmount"] = 50000, ["purpose"] = "Home", ["applicantName"] = "J" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("post-quantum only");
    }

    [Fact]
    public async Task SubmitAction_WithValidRequest_ReturnsActionSubmissionResponse()
    {
        // Arrange
        var blueprint = await CreateAndPublishBlueprint();

        var seededInstanceId = "instance-0";
        await SeedInstanceAsync(seededInstanceId, blueprint.Id, "register-001");
        var submissionRequest = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            InstanceId = seededInstanceId,
            ActionId = "1", // Action ID 1 = Submit Loan Application
            SenderWallet = "wallet-applicant",
            RegisterAddress = "register-001",
            PayloadData = new Dictionary<string, object>
            {
                ["loanAmount"] = 50000,
                ["purpose"] = "Home Purchase",
                ["applicantName"] = "John Doe"
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/actions", submissionRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ActionSubmissionResponse>();
        result.Should().NotBeNull();
        result!.TransactionHash.Should().NotBeNullOrEmpty();
        result.InstanceId.Should().NotBeNullOrEmpty();
        result.SerializedTransaction.Should().NotBeNullOrEmpty();
        result.Timestamp.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SubmitAction_WithFiles_CreatesFileTransactions()
    {
        // Arrange
        var blueprint = await CreateAndPublishBlueprint();

        var fileContent = "This is a test file content"u8.ToArray();
        var seededInstanceId1 = "instance-1";
        await SeedInstanceAsync(seededInstanceId1, blueprint.Id, "register-001");
        var submissionRequest = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            InstanceId = seededInstanceId1,
            ActionId = "1", // Action ID 1 = Submit Loan Application
            SenderWallet = "wallet-applicant",
            RegisterAddress = "register-001",
            PayloadData = new Dictionary<string, object>
            {
                ["loanAmount"] = 50000
            },
            Files = new List<FileAttachment>
            {
                new FileAttachment
                {
                    FileName = "application.pdf",
                    ContentType = "application/pdf",
                    ContentBase64 = Convert.ToBase64String(fileContent)
                }
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/actions", submissionRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ActionSubmissionResponse>();
        result.Should().NotBeNull();
        result!.FileTransactionHashes.Should().NotBeNull();
        result.FileTransactionHashes.Should().HaveCount(1);
    }

    [Fact]
    public async Task SubmitAction_WithInvalidBlueprintId_ReturnsBadRequest()
    {
        // Arrange
        var submissionRequest = new ActionSubmissionRequest
        {
            BlueprintId = "non-existent-blueprint",
            InstanceId = "instance-that-does-not-exist",
            ActionId = "1",
            SenderWallet = "wallet-applicant",
            RegisterAddress = "register-001",
            PayloadData = new Dictionary<string, object>()
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/actions", submissionRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SubmitAction_WithInvalidActionId_ReturnsBadRequest()
    {
        // Arrange
        var blueprint = await CreateAndPublishBlueprint();

        var seededInstanceId3 = "instance-3";
        await SeedInstanceAsync(seededInstanceId3, blueprint.Id, "register-001");
        var submissionRequest = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            InstanceId = seededInstanceId3,
            ActionId = "999", // Non-existent action ID
            SenderWallet = "wallet-applicant",
            RegisterAddress = "register-001",
            PayloadData = new Dictionary<string, object>()
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/actions", submissionRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region GET /api/actions/{wallet}/{register} (Paginated)

    [Fact]
    public async Task GetActions_WithExistingActions_ReturnsPaginatedResults()
    {
        // Arrange
        var wallet = "wallet-test-001";
        var register = "register-test-001";
        var blueprint = await CreateAndPublishBlueprint();

        // Submit multiple actions with unique InstanceId to avoid idempotency-key collisions
        for (int i = 0; i < 5; i++)
        {
            await SeedInstanceAsync($"instance-paginated-{i}", blueprint.Id, "register-001");
            var request = new ActionSubmissionRequest
            {
                BlueprintId = blueprint.Id,
                ActionId = "1", // Action ID 1 = Submit Loan Application
                SenderWallet = wallet,
                RegisterAddress = register,
                InstanceId = $"instance-paginated-{i}",
                PayloadData = new Dictionary<string, object>
                {
                    ["iteration"] = i
                }
            };

            var postResponse = await _client.PostAsJsonAsync("/api/actions", request);
            postResponse.EnsureSuccessStatusCode();
        }

        // Act
        var response = await _client.GetAsync($"/api/actions/{wallet}/{register}?page=1&pageSize=3");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<PagedResult>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        result.Should().NotBeNull();
        result!.TotalCount.Should().Be(5);
        result.Page.Should().Be(1);
        result.PageSize.Should().Be(3);
        result.TotalPages.Should().Be(2);
    }

    [Fact]
    public async Task GetActions_WithNoActions_ReturnsEmptyResult()
    {
        // Arrange
        var wallet = "wallet-empty";
        var register = "register-empty";

        // Act
        var response = await _client.GetAsync($"/api/actions/{wallet}/{register}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<PagedResult>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        result.Should().NotBeNull();
        result!.TotalCount.Should().Be(0);
    }

    #endregion

    #region GET /api/actions/{wallet}/{register}/{tx}

    [Fact]
    public async Task GetActionDetails_WithExistingAction_ReturnsActionDetails()
    {
        // Arrange
        var wallet = "wallet-details-test";
        var register = "register-details-test";
        var blueprint = await CreateAndPublishBlueprint();

        var seededInstanceId4 = "instance-4";
        await SeedInstanceAsync(seededInstanceId4, blueprint.Id, "register-001");
        var submissionRequest = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            InstanceId = seededInstanceId4,
            ActionId = "1",
            SenderWallet = wallet,
            RegisterAddress = register,
            PayloadData = new Dictionary<string, object>
            {
                ["test"] = "value"
            }
        };

        var submitResponse = await _client.PostAsJsonAsync("/api/actions", submissionRequest);
        var submitted = await submitResponse.Content.ReadFromJsonAsync<ActionSubmissionResponse>();

        // Act
        var response = await _client.GetAsync($"/api/actions/{wallet}/{register}/{submitted!.TransactionHash}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ActionDetailsResponse>();
        result.Should().NotBeNull();
        result!.TransactionHash.Should().Be(submitted.TransactionHash);
        result.BlueprintId.Should().Be(blueprint.Id);
        result.ActionId.Should().Be("1");
        result.SenderWallet.Should().Be(wallet);
        result.RegisterAddress.Should().Be(register);
    }

    [Fact]
    public async Task GetActionDetails_WithNonExistentAction_ReturnsNotFound()
    {
        // Arrange
        var wallet = "wallet-notfound";
        var register = "register-notfound";
        var txHash = "non-existent-hash";

        // Act
        var response = await _client.GetAsync($"/api/actions/{wallet}/{register}/{txHash}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region POST /api/actions/reject

    [Fact]
    public async Task RejectAction_WithValidRequest_ReturnsRejectionResponse()
    {
        // Arrange
        var wallet = "wallet-reject-test";
        var register = "register-reject-test";
        var blueprint = await CreateAndPublishBlueprint();

        // Submit an action first
        var seededInstanceId5 = "instance-5";
        await SeedInstanceAsync(seededInstanceId5, blueprint.Id, "register-001");
        var submissionRequest = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            InstanceId = seededInstanceId5,
            ActionId = "1",
            SenderWallet = wallet,
            RegisterAddress = register,
            PayloadData = new Dictionary<string, object>()
        };

        var submitResponse = await _client.PostAsJsonAsync("/api/actions", submissionRequest);
        var submitted = await submitResponse.Content.ReadFromJsonAsync<ActionSubmissionResponse>();

        // Reject the action
        var rejectionRequest = new ActionRejectionRequest
        {
            TransactionHash = submitted!.TransactionHash,
            Reason = "Insufficient documentation",
            SenderWallet = "wallet-officer",
            RegisterAddress = register
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/actions/reject", rejectionRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ActionSubmissionResponse>();
        result.Should().NotBeNull();
        result!.TransactionHash.Should().NotBeNullOrEmpty();
        result.TransactionHash.Should().NotBe(submitted.TransactionHash);
        result.InstanceId.Should().Be(submitted.InstanceId);
    }

    [Fact]
    public async Task RejectAction_WithNonExistentTransaction_ReturnsNotFound()
    {
        // Arrange
        var rejectionRequest = new ActionRejectionRequest
        {
            TransactionHash = "non-existent-tx",
            Reason = "Test rejection",
            SenderWallet = "wallet-test",
            RegisterAddress = "register-test"
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/actions/reject", rejectionRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region GET /api/files/{wallet}/{register}/{tx}/{fileId}

    [Fact]
    public async Task GetFile_WithExistingFile_ReturnsFileContent()
    {
        // Arrange
        var wallet = "wallet-file-test";
        var register = "register-file-test";
        var blueprint = await CreateAndPublishBlueprint();

        var fileContent = "Test file content for integration test"u8.ToArray();
        var seededInstanceId6 = "instance-6";
        await SeedInstanceAsync(seededInstanceId6, blueprint.Id, "register-001");
        var submissionRequest = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            InstanceId = seededInstanceId6,
            ActionId = "1",
            SenderWallet = wallet,
            RegisterAddress = register,
            PayloadData = new Dictionary<string, object>(),
            Files = new List<FileAttachment>
            {
                new FileAttachment
                {
                    FileName = "test-document.txt",
                    ContentType = "text/plain",
                    ContentBase64 = Convert.ToBase64String(fileContent)
                }
            }
        };

        var submitResponse = await _client.PostAsJsonAsync("/api/actions", submissionRequest);
        var submitted = await submitResponse.Content.ReadFromJsonAsync<ActionSubmissionResponse>();

        var fileId = submitted!.FileTransactionHashes!.First();

        // Act
        var response = await _client.GetAsync($"/api/files/{wallet}/{register}/{submitted.TransactionHash}/{fileId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsByteArrayAsync();
        content.Should().Equal(fileContent);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
    }

    [Fact]
    public async Task GetFile_WithNonExistentFile_ReturnsNotFound()
    {
        // Arrange
        var wallet = "wallet-file-notfound";
        var register = "register-file-notfound";
        var txHash = "non-existent-tx";
        var fileId = "non-existent-file";

        // Act
        var response = await _client.GetAsync($"/api/files/{wallet}/{register}/{txHash}/{fileId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region Helper Methods

    private BlueprintModel CreateTestBlueprint()
    {
        return new BlueprintModel
        {
            Title = "Loan Application Blueprint",
            Description = "A blueprint for loan application processing",
            Participants = new List<ParticipantModel>
            {
                new ParticipantModel
                {
                    Id = "applicant",
                    Name = "Loan Applicant"
                },
                new ParticipantModel
                {
                    Id = "loan-officer",
                    Name = "Loan Officer"
                }
            },
            Actions = new List<ActionModel>
            {
                new ActionModel
                {
                    Id = 1,
                    Title = "Submit Loan Application",
                    Description = "Applicant submits their loan application",
                    Sender = "applicant"
                },
                new ActionModel
                {
                    Id = 2,
                    Title = "Review Application",
                    Description = "Loan officer reviews the application",
                    Sender = "loan-officer"
                }
            }
        };
    }

    private async Task<BlueprintModel> CreateAndPublishBlueprint()
    {
        var blueprint = CreateTestBlueprint();

        // Create blueprint
        var createResponse = await _client.PostAsJsonAsync("/api/blueprints", blueprint);
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintModel>();

        // Publish blueprint to a test register
        var publishContent = JsonContent.Create(new { registerId = "test-register-001" });
        var publishResponse = await _client.PostAsync($"/api/blueprints/{created!.Id}/publish", publishContent);
        publishResponse.EnsureSuccessStatusCode();

        return created;
    }

    /// <summary>
    /// Seeds an instance with the definition pin the publish above assigned (Feature 195).
    /// </summary>
    /// <remarks>
    /// These tests used to POST actions against instance ids that were never created — the endpoint
    /// tolerated it because it resolved the blueprint by id alone. It cannot now, and should not: an
    /// action with no instance has no pin, and with no pin there is no way to know which definition
    /// to validate the payload against. Falling back to "latest" is exactly the defect this feature
    /// removes, so the endpoint refuses and the fixture supplies a real instance instead.
    /// </remarks>
    private async Task SeedInstanceAsync(string instanceId, string blueprintId, string registerId)
    {
        using var scope = _factory.Services.CreateScope();

        var published = await scope.ServiceProvider
            .GetRequiredService<IPublishedBlueprintStore>()
            .GetVersionsAsync(blueprintId);

        var definition = published.LastOrDefault()
            ?? throw new InvalidOperationException(
                $"Blueprint {blueprintId} was not published, so there is no definition to pin to.");

        await scope.ServiceProvider.GetRequiredService<IInstanceStore>().CreateAsync(new Instance
        {
            Id = instanceId,
            BlueprintId = blueprintId,
            BlueprintVersion = definition.Version,
            BlueprintDefinitionTxId = definition.PublicationTxId,
            RegisterId = registerId,
            State = InstanceState.Active,
            TenantId = "test-tenant",
            CurrentActionIds = definition.Blueprint.Actions.Select(a => a.Id).ToList(),
        });
    }

    #endregion

    #region Helper DTOs for Deserialization

    private class PagedResult
    {
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public int TotalPages { get; set; }
    }

    #endregion
}
