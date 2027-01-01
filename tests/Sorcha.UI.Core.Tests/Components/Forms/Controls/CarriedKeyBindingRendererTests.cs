// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using Moq;
using Sorcha.Blueprint.Models;
using Sorcha.UI.Core.Components.Forms.Controls;
using Sorcha.UI.Core.Models.Forms;
using Sorcha.UI.Core.Services.DeviceKeys;
using Sorcha.UI.Core.Services.HolderKeys;
using Xunit;

namespace Sorcha.UI.Core.Tests.Components.Forms.Controls;

/// <summary>
/// SEC-016 PR 9: both carried-key renderers write the key-binding leaves of an ML-KEM-768 delivery key
/// (<see cref="HolderKeySchemaExtension.CarriedBindingLeafNames"/>) beside it, so the issuer can verify
/// the key is the citizen's own; and write none for a legacy (unbound) key.
/// </summary>
public class CarriedKeyBindingRendererTests : BunitContext
{
    private const string JwkJson = """{"kty":"EC","crv":"P-256","x":"X","y":"Y"}""";

    private readonly Mock<IDeviceKeyProvider> _device = new();
    private readonly Mock<IHolderKeyClient> _holderKeys = new();

    public CarriedKeyBindingRendererTests()
    {
        Services.AddMudServices();
        Services.AddSingleton(_device.Object);
        Services.AddSingleton(_holderKeys.Object);
        JSInterop.Mode = JSRuntimeMode.Loose;
        _device.Setup(d => d.GetDevicePublicJwkAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((JsonElement?)JsonDocument.Parse(JwkJson).RootElement.Clone());
    }

    private static HolderKeysView Bound() => new()
    {
        HolderJwk = JsonDocument.Parse(JwkJson).RootElement.Clone(),
        EncryptionPublicKey = "kem-public-key",
        Algorithm = "ML-KEM-768",
        WalletAddress = "ws1qcitizen",
        KeyVersion = 1,
        Binding = "binding-signature",
        SigningPublicKey = "signing-public-key",
        SigningAlgorithm = "ED25519"
    };

    private static HolderKeysView Legacy() => new()
    {
        HolderJwk = JsonDocument.Parse(JwkJson).RootElement.Clone(),
        EncryptionPublicKey = "p256-signing-key",
        Algorithm = "NISTP256",
        WalletAddress = "ws1qcitizen"
    };

    private IRenderedComponent<Bunit.Rendering.ContainerFragment> RenderWith<TRenderer>(FormContext ctx, string controlType, string scope)
        where TRenderer : IComponent
        => Render(builder =>
        {
            builder.OpenComponent<CascadingValue<FormContext>>(0);
            builder.AddAttribute(1, "Value", ctx);
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
            {
                inner.OpenComponent<TRenderer>(0);
                inner.AddAttribute(1, "Control", new Control
                {
                    ControlType = controlType == "device" ? ControlTypes.DeviceKey : ControlTypes.HolderKey,
                    Scope = scope,
                    Title = "Keys"
                });
                inner.CloseComponent();
            }));
            builder.CloseComponent();
        });

    [Theory]
    [InlineData("holder")]
    [InlineData("device")]
    public void ABoundKemKey_IsCarriedWithItsBinding(string renderer)
    {
        _holderKeys.Setup(h => h.GetHolderKeysAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Bound());
        var ctx = new FormContext { AllFieldsDisclosed = true };
        var cut = renderer == "device"
            ? RenderWith<DeviceKeyRenderer>(ctx, renderer, "/keys")
            : RenderWith<HolderKeyRenderer>(ctx, renderer, "/keys");

        cut.WaitForAssertion(() => ctx.FormData.Should().ContainKey("/keys/signingAlgorithm"));

        ctx.FormData["/keys/encryptionPublicKey"].Should().Be("kem-public-key");
        ctx.FormData["/keys/algorithm"].Should().Be("ML-KEM-768");
        ctx.FormData["/keys/keyVersion"].Should().Be(1);
        ctx.FormData["/keys/binding"].Should().Be("binding-signature");
        ctx.FormData["/keys/signingPublicKey"].Should().Be("signing-public-key");
        ctx.FormData["/keys/signingAlgorithm"].Should().Be("ED25519");
        HolderKeySchemaExtension.CarriedBindingLeafNames.Should().OnlyContain(leaf => ctx.FormData.ContainsKey($"/keys/{leaf}"));
    }

    [Theory]
    [InlineData("holder")]
    [InlineData("device")]
    public void ALegacyKey_CarriesNoBindingLeaves(string renderer)
    {
        _holderKeys.Setup(h => h.GetHolderKeysAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Legacy());
        var ctx = new FormContext { AllFieldsDisclosed = true };
        var cut = renderer == "device"
            ? RenderWith<DeviceKeyRenderer>(ctx, renderer, "/keys")
            : RenderWith<HolderKeyRenderer>(ctx, renderer, "/keys");

        cut.WaitForAssertion(() => ctx.FormData.Should().ContainKey("/keys/algorithm"));

        ctx.FormData["/keys/algorithm"].Should().Be("NISTP256");
        HolderKeySchemaExtension.CarriedBindingLeafNames.Should().NotContain(leaf => ctx.FormData.ContainsKey($"/keys/{leaf}"));
    }
}
