using System.Net;
using System.Text;
using System.Text.Json;
using BTCPayServer.Client;
using BTCPayServer.Tests;
using Xunit;

namespace BTCPayserver.Plugins.Cashu.Tests.Integration.E2E;

[Trait("Category", "Integration")]
[Trait("Playwright", "Playwright")]
[Collection(nameof(NonParallelizableCollectionDefinition))]
public class CashuCheckoutAvailabilityTests(ITestOutputHelper helper) : UnitTestBase(helper)
{
    // Keeps invoices payable when neither Cashu nor Lightning is available: BTCPay refuses
    // to create an invoice that has no payment method at all.
    private const string OnChainDerivationScheme =
        "tpubD6NzVbkrYhZ4XxNXjYTcRujMc8z8734diCthtFGgDMimbG5hUsKBuSTCuUyxWL7YwP7R4A5StMTRQiZnb6vE4pdHWPgy9hbiHuVJfBMumUu-[legacy]";

    [Theory]
    [InlineData("AutoConvert", "disabled", false)]
    [InlineData("AutoConvert", "removed", false)]
    [InlineData("HoldWhenTrusted", "disabled", false)]
    [InlineData("HoldWhenTrusted", "removed", false)]
    [InlineData("TrustedMintsOnly", "disabled", true)]
    [InlineData("TrustedMintsOnly", "removed", true)]
    public async Task CashuIsOfferedAtCheckoutOnlyWhenItsLightningRequirementIsMet(
        string paymentModel,
        string lightningChange,
        bool offeredWithoutLightning
    )
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();
        await s.RegisterNewUser(isAdmin: true);
        await s.SkipWizard();
        var (_, storeId) = await s.CreateNewStore();
        await s.SetupLightningNode();

        var client = await s.AsTestAccount().CreateClient(Policies.Unrestricted);
        using var http = new HttpClient { BaseAddress = s.ServerUri };
        http.DefaultRequestHeaders.Add("Authorization", $"token {client.APIKey}");

        var storeApi = $"/api/v1/stores/{storeId}";
        await Send(http, HttpMethod.Put, $"{storeApi}/payment-methods/BTC-CHAIN",
            new { enabled = true, config = OnChainDerivationScheme });
        await Send(http, HttpMethod.Post, $"{storeApi}/cashu/wallet", new { });
        var config = await Send(http, HttpMethod.Put, $"{storeApi}/cashu", new
        {
            enabled = true,
            paymentModel,
            trustedMintsUrls = new[] { PlaywrightTesterCashuUtils.GetCdkMintUrl() }
        });
        // without Lightning the mode would have been replaced with TrustedMintsOnly
        Assert.Equal(paymentModel, config.GetProperty("paymentModel").GetString());

        await AssertOfferedMethods(http, storeId, cashu: true, lightning: true);

        if (lightningChange == "removed")
            await Send(http, HttpMethod.Delete, $"{storeApi}/payment-methods/BTC-LN");
        else
            await Send(http, HttpMethod.Put, $"{storeApi}/payment-methods/BTC-LN", new { enabled = false });

        await AssertOfferedMethods(http, storeId, cashu: offeredWithoutLightning, lightning: false);
    }

    /// <summary>
    /// Creates an invoice and checks which payment methods it offers, both on the invoice itself
    /// and in the model the customer's checkout page is rendered from.
    /// </summary>
    private async Task AssertOfferedMethods(HttpClient http, string storeId, bool cashu, bool lightning)
    {
        var invoice = await Send(http, HttpMethod.Post, $"/api/v1/stores/{storeId}/invoices",
            new { amount = 5000, currency = "SATS" });
        var invoiceId = invoice.GetProperty("id").GetString();

        var onInvoice = MethodIds(await Send(http, HttpMethod.Get,
            $"/api/v1/stores/{storeId}/invoices/{invoiceId}/payment-methods"));
        var checkout = await Send(http, HttpMethod.Get, $"/i/{invoiceId}/status");
        var atCheckout = MethodIds(checkout.GetProperty("availablePaymentMethods"));
        helper.WriteLine($"invoice: {string.Join(", ", onInvoice)}; checkout: {string.Join(", ", atCheckout)}");

        foreach (var methods in new[] { onInvoice, atCheckout })
        {
            Assert.Contains("BTC-CHAIN", methods);
            Assert.Equal(lightning, methods.Contains("BTC-LN"));
            Assert.Equal(cashu, methods.Contains("CASHU"));
        }
    }

    private static List<string?> MethodIds(JsonElement methods) =>
        methods.EnumerateArray().Select(m => m.GetProperty("paymentMethodId").GetString()).ToList();

    private static async Task<JsonElement> Send(HttpClient http, HttpMethod method, string path, object? payload = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (payload is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {path}: {(int)response.StatusCode} {body}");
        return string.IsNullOrEmpty(body) ? default : JsonDocument.Parse(body).RootElement;
    }
}
