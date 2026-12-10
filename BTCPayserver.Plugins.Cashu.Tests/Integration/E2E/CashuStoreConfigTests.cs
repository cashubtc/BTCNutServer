using System.Net;
using System.Text;
using System.Text.Json;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Tests;
using Xunit;

namespace BTCPayserver.Plugins.Cashu.Tests.Integration.E2E;

[Trait("Category", "Integration")]
[Trait("Playwright", "Playwright")]
[Collection(nameof(NonParallelizableCollectionDefinition))]
public class CashuStoreConfigTests(ITestOutputHelper helper) : UnitTestBase(helper)
{
    private static readonly string[] Mints =
    [
        PlaywrightTesterCashuUtils.GetCdkMintUrl(),
        PlaywrightTesterCashuUtils.GetNutshellMintUrl(),
    ];

    [Theory]
    [InlineData("TrustedMintsOnly")]
    [InlineData("HoldWhenTrusted")]
    [InlineData("AutoConvert")]
    public async Task ReenablingCashuKeepsItsSettings(string paymentModel)
    {
        await using var s = CreatePlaywrightTester();
        var (storeId, http) = await SetupStore(s);
        using var _ = http;

        var enabled = await Configure(http, paymentModel);
        var disabled = enabled with { Enabled = false };

        await SaveInUi(s, storeId, enable: false);
        Assert.Equal(disabled, await GetConfig(http));

        await SaveInUi(s, storeId, enable: true);
        Assert.Equal(enabled, await GetConfig(http));

        // the API keeps them too
        await Send(http, HttpMethod.Put, new { enabled = false });
        Assert.Equal(disabled, await GetConfig(http));

        await Send(http, HttpMethod.Put, new { enabled = true });
        Assert.Equal(enabled, await GetConfig(http));
    }

    [Fact]
    public async Task SavingWithoutLightningKeepsTrustedMints()
    {
        await using var s = CreatePlaywrightTester();
        var (storeId, http) = await SetupStore(s);
        using var _ = http;

        var config = await Configure(http, "HoldWhenTrusted");

        // this mode needs Lightning, so the settings page now shows Cashu as disabled
        await Send(http, HttpMethod.Put, new { enabled = false }, "/payment-methods/BTC-LN");

        await SaveInUi(s, storeId, enable: true);
        Assert.Equal(config with { PaymentModel = "TrustedMintsOnly" }, await GetConfig(http));
    }

    [Fact]
    public async Task EnablingCashuForTheFirstTimeUsesDefaultsThatCanBeChanged()
    {
        await using var s = CreatePlaywrightTester();
        var (storeId, http) = await SetupStore(s);
        using var _ = http;

        await SaveInUi(s, storeId, enable: true);
        Assert.Equal(new Config(true, "TrustedMintsOnly", "", "3/3/3"), await GetConfig(http));

        await SaveInUi(s, storeId, enable: true, async () =>
        {
            await s.Page.Locator("label[for='holdWhenTrusted']").ClickAsync();
            await s.Page.Locator("#mintUrl").FillAsync(Mints[0]);
            await s.Page.Locator("[data-action='add-mint']").ClickAsync();
        });
        Assert.Equal(new Config(true, "HoldWhenTrusted", Mints[0], "3/3/3"), await GetConfig(http));

        // a mint that was removed on purpose stays removed
        var withoutMints = new Config(true, "HoldWhenTrusted", "", "3/3/3");
        await SaveInUi(s, storeId, enable: true, () => s.Page.Locator(".remove-mint-btn").ClickAsync());
        Assert.Equal(withoutMints, await GetConfig(http));

        await SaveInUi(s, storeId, enable: false);
        await SaveInUi(s, storeId, enable: true);
        Assert.Equal(withoutMints, await GetConfig(http));
    }

    /// <summary>Creates a store with a Lightning node and a Cashu wallet.</summary>
    private static async Task<(string StoreId, HttpClient Http)> SetupStore(PlaywrightTester s)
    {
        await s.StartAsync();
        await s.RegisterNewUser(isAdmin: true);
        await s.SkipWizard();
        var (_, storeId) = await s.CreateNewStore();
        await s.SetupLightningNode();

        var client = await s.AsTestAccount().CreateClient(Policies.Unrestricted);
        var http = new HttpClient { BaseAddress = new Uri(s.ServerUri, $"/api/v1/stores/{storeId}/") };
        http.DefaultRequestHeaders.Add("Authorization", $"token {client.APIKey}");
        await Send(http, HttpMethod.Post, new { }, "/cashu/wallet");
        return (storeId, http);
    }

    private static async Task<Config> Configure(HttpClient http, string paymentModel)
    {
        await Send(http, HttpMethod.Put, new
        {
            enabled = true,
            paymentModel,
            trustedMintsUrls = Mints,
            feeConfig = new { maxKeysetFee = 7, maxLightningFee = 8, customerFeeAdvance = 9 }
        });

        var config = await GetConfig(http);
        Assert.Equal(new Config(true, paymentModel, string.Join(";", Mints), "7/8/9"), config);
        return config;
    }

    private static async Task SaveInUi(PlaywrightTester s, string storeId, bool enable, Func<Task>? edit = null)
    {
        await s.GoToCashuStoreConfig(storeId);
        await s.Page.Locator("input[id='Enabled']").SetCheckedAsync(enable);
        if (edit is not null)
            await edit();
        await s.ClickPagePrimary();
        await s.FindAlertMessage(StatusMessageModel.StatusSeverity.Success);
    }

    private static async Task<Config> GetConfig(HttpClient http)
    {
        var config = await Send(http, HttpMethod.Get);
        var fees = config.GetProperty("feeConfig");
        return new Config(
            config.GetProperty("enabled").GetBoolean(),
            config.GetProperty("paymentModel").GetString(),
            string.Join(";", config.GetProperty("trustedMintsUrls").EnumerateArray().Select(m => m.GetString())),
            $"{fees.GetProperty("maxKeysetFee")}/{fees.GetProperty("maxLightningFee")}/{fees.GetProperty("customerFeeAdvance")}"
        );
    }

    private static async Task<JsonElement> Send(HttpClient http, HttpMethod method, object? payload = null, string path = "/cashu")
    {
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        if (payload is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {path}: {(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private record Config(bool Enabled, string? PaymentModel, string Mints, string Fees);
}
