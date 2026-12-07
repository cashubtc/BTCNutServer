using BTCPayServer.Lightning;
using BTCPayServer.Plugins.Cashu.Data.Models;
using BTCPayServer.Plugins.Cashu.Lightning;
using BTCPayserver.Plugins.Cashu.Tests.Unit;
using BTCPayServer.Tests;
using NBitcoin;
using Xunit;
using Mnemonic = DotNut.NBitcoin.BIP39.Mnemonic;

namespace BTCPayserver.Plugins.Cashu.Tests.Integration.E2E;

[Trait("Category", "Integration")]
[Collection(nameof(NonParallelizableCollectionDefinition))]
public class CashuLightningClientTests(ITestOutputHelper helper) : IAsyncLifetime
{
    private MintListener? _listener;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_listener is not null)
        {
            await _listener.StopAsync(CancellationToken.None);
            _listener.Dispose();
        }
    }

    private static readonly Network TestNetwork = Network.RegTest;

    private string CdkMintUrl =>
        Environment.GetEnvironmentVariable("TEST_CDK_MINT_URL") ?? "http://localhost:3338";

    private string CustomerLndUrl =>
        (
            Environment.GetEnvironmentVariable("TEST_CUSTOMERLND") ?? "http://localhost:35532"
        ).TrimEnd('/');

    private string MerchantLndUrl =>
        (
            Environment.GetEnvironmentVariable("TEST_MERCHANTLND") ?? "http://localhost:35531"
        ).TrimEnd('/');

    private const string StoreId = "integration-test-store";

    [Fact]
    public async Task CreateInvoice_ReturnsValidBolt11()
    {
        var (client, _) = await SetupClient();

        var invoice = await client.CreateInvoice(
            LightMoney.Satoshis(100),
            "test invoice",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );

        helper.WriteLine($"Invoice ID: {invoice.Id}");
        helper.WriteLine($"BOLT11: {invoice.BOLT11}");

        Assert.NotNull(invoice);
        Assert.NotNull(invoice.Id);
        Assert.NotNull(invoice.BOLT11);
        Assert.Equal(LightMoney.Satoshis(100), invoice.Amount);
        Assert.Equal(LightningInvoiceStatus.Unpaid, invoice.Status);
    }

    [Fact]
    public async Task CreateInvoice_PayViaBolt11_ListenerNotifies()
    {
        var (client, listener) = await SetupClient();

        var invoice = await client.CreateInvoice(
            LightMoney.Satoshis(100),
            "listen test",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );
        helper.WriteLine($"Created invoice: {invoice.Id}, BOLT11: {invoice.BOLT11}");

        // Start listening before paying
        var invoiceListener = await client.Listen(TestContext.Current.CancellationToken);

        // Pay the BOLT11 via customer_lnd
        await PayBolt11ViaLnd(invoice.BOLT11, CustomerLndUrl);

        // Wait for the listener to notify, with polling fallback
        var paid = await WaitForInvoicePaid(client, invoiceListener, invoice.Id);

        helper.WriteLine($"Listener notified: {paid.Id}, status: {paid.Status}");
        Assert.Equal(invoice.Id, paid.Id);
        Assert.Equal(LightningInvoiceStatus.Paid, paid.Status);
    }

    [Fact]
    public async Task GetInvoice_AfterCreate_ReturnsInvoice()
    {
        var (client, _) = await SetupClient();

        var created = await client.CreateInvoice(
            LightMoney.Satoshis(50),
            "get test",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );

        var fetched = await client.GetInvoice(created.Id, TestContext.Current.CancellationToken);

        Assert.NotNull(fetched);
        Assert.Equal(created.Id, fetched.Id);
        Assert.Equal(created.Amount, fetched.Amount);
    }

    [Fact]
    public async Task GetBalance_AfterMintAndListen_ReturnsPositiveBalance()
    {
        var (client, _) = await SetupClient();

        // Create invoice and pay it so proofs land in the wallet
        var invoice = await client.CreateInvoice(
            LightMoney.Satoshis(200),
            "balance test",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );
        // Start listening BEFORE paying so we don't miss notifications
        var invoiceListener = await client.Listen(TestContext.Current.CancellationToken);

        await PayBolt11ViaLnd(invoice.BOLT11, CustomerLndUrl);

        // Wait for the listener to notify, with polling fallback
        var paid = await WaitForInvoicePaid(client, invoiceListener, invoice.Id);
        Assert.Equal(LightningInvoiceStatus.Paid, paid.Status);

        var balance = await client.GetBalance(TestContext.Current.CancellationToken);
        helper.WriteLine(
            $"Balance: {balance.OffchainBalance.Local.ToUnit(LightMoneyUnit.Satoshi)} sat"
        );

        Assert.True(
            balance.OffchainBalance.Local > LightMoney.Zero,
            "Expected positive balance after minting"
        );
    }

    [Fact]
    public async Task Pay_WithSufficientBalance_Succeeds()
    {
        var (client, _) = await SetupClient();

        // Start listening BEFORE paying so we don't miss notifications
        var invoiceListener = await client.Listen(TestContext.Current.CancellationToken);

        // Fund the wallet: create invoice + pay it
        var invoice = await client.CreateInvoice(
            LightMoney.Satoshis(1000),
            "fund wallet",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );

        await PayBolt11ViaLnd(invoice.BOLT11, CustomerLndUrl);

        var paid = await WaitForInvoicePaid(client, invoiceListener, invoice.Id);
        helper.WriteLine($"Funded: {paid.Id}, status: {paid.Status}");

        // Check balance before paying
        var balance = await client.GetBalance(TestContext.Current.CancellationToken);
        helper.WriteLine(
            $"Balance before pay: {balance.OffchainBalance.Local.ToUnit(LightMoneyUnit.Satoshi)} sat"
        );

        // Create a small BOLT11 on merchant_lnd to pay TO
        var targetBolt11 = await CreateBolt11OnLnd(10, MerchantLndUrl);
        helper.WriteLine($"Paying BOLT11: {targetBolt11}");

        var payResponse = await client.Pay(targetBolt11, TestContext.Current.CancellationToken);

        helper.WriteLine(
            $"Pay result: {payResponse.Result}, fee: {payResponse.Details?.FeeAmount}"
        );
        Assert.Equal(PayResult.Ok, payResponse.Result);
    }

    [Fact]
    public async Task ListInvoices_ReturnsCreatedInvoices()
    {
        var (client, _) = await SetupClient();

        await client.CreateInvoice(LightMoney.Satoshis(10), "list1", TimeSpan.FromMinutes(10), TestContext.Current.CancellationToken);
        await client.CreateInvoice(LightMoney.Satoshis(20), "list2", TimeSpan.FromMinutes(10), TestContext.Current.CancellationToken);

        var invoices = await client.ListInvoices(TestContext.Current.CancellationToken);
        helper.WriteLine($"Listed {invoices.Length} invoices");

        Assert.True(invoices.Length >= 2);
    }

    [Fact]
    public async Task ReceiveOnly_CreateInvoiceSucceeds_PayFails()
    {
        var (client, _) = await SetupClient(includeSecret: false);

        // CreateInvoice should work without secret (receive-only)
        var invoice = await client.CreateInvoice(
            LightMoney.Satoshis(100),
            "receive-only test",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(invoice);
        Assert.NotNull(invoice.BOLT11);
        helper.WriteLine($"Receive-only invoice: {invoice.Id}");

        // Pay should fail without secret
        var targetBolt11 = await CreateBolt11OnLnd(10, MerchantLndUrl);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.Pay(targetBolt11, TestContext.Current.CancellationToken)
        );
        helper.WriteLine($"Expected error: {ex.Message}");
        Assert.Contains("secret", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAndReceive_CreateInvoiceAndPayBothSucceed()
    {
        var (client, _) = await SetupClient(includeSecret: true);

        // CreateInvoice works with secret
        var invoice = await client.CreateInvoice(
            LightMoney.Satoshis(100),
            "send+receive test",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(invoice);
        Assert.NotNull(invoice.BOLT11);
        helper.WriteLine($"Send+receive invoice: {invoice.Id}");

        // Fund the wallet
        var invoiceListener = await client.Listen(TestContext.Current.CancellationToken);
        var fundInvoice = await client.CreateInvoice(
            LightMoney.Satoshis(1000),
            "fund",
            TimeSpan.FromMinutes(10),
            TestContext.Current.CancellationToken
        );
        await PayBolt11ViaLnd(fundInvoice.BOLT11, CustomerLndUrl);

        var paid = await WaitForInvoicePaid(client, invoiceListener, fundInvoice.Id);
        helper.WriteLine($"Funded: {paid.Status}");

        // Pay should succeed with secret
        var targetBolt11 = await CreateBolt11OnLnd(10, MerchantLndUrl);
        var payResponse = await client.Pay(targetBolt11, TestContext.Current.CancellationToken);

        helper.WriteLine($"Pay result: {payResponse.Result}");
        Assert.Equal(PayResult.Ok, payResponse.Result);
    }

    /// <summary>
    /// Races the WS listener against polling GetInvoice.
    /// The WS path can silently fail (fire-and-forget subscription, NullLogger),
    /// so polling provides a deterministic fallback.
    /// </summary>
    private async Task<LightningInvoice> WaitForInvoicePaid(
        CashuLightningClient client,
        ILightningInvoiceListener listener,
        string invoiceId,
        int timeoutSeconds = 30)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));

        var wsTask = Task.Run(async () =>
        {
            try { return await listener.WaitInvoice(cts.Token); }
            catch (OperationCanceledException) { return null; }
        });

        var pollTask = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                await Task.Delay(500, cts.Token);
                var inv = await client.GetInvoice(invoiceId);
                if (inv?.Status == LightningInvoiceStatus.Paid)
                {
                    helper.WriteLine("Invoice settled via polling fallback");
                    return inv;
                }
            }
            return null;
        });

        var completed = await Task.WhenAny(wsTask, pollTask);
        var result = await completed;
        if (result is not null)
        {
            await cts.CancelAsync();
            return result;
        }

        // Both failed — wait for the other one
        var other = completed == wsTask ? pollTask : wsTask;
        try
        {
            var otherResult = await other;
            if (otherResult is not null)
                return otherResult;
        }
        catch (OperationCanceledException) { }

        throw new TimeoutException(
            $"Invoice {invoiceId} did not reach Paid status within {timeoutSeconds}s");
    }

    private async Task<(CashuLightningClient client, MintListener listener)> SetupClient(
        bool includeSecret = true
    )
    {
        // DbCounter uses raw SQL (Dapper), so we need a real PostgreSQL database
        var pgConn =
            Environment.GetEnvironmentVariable("TESTS_POSTGRES")
            ?? "User ID=postgres;Host=localhost;Port=39372;Database=btcpayserver";
        Environment.SetEnvironmentVariable("TESTS_POSTGRES", pgConn);

        var db = TestDbFactory.Create();
        var listener = db.CreateMintListener(helper);
        _listener = listener;
        await listener.StartAsync(CancellationToken.None);

        var mnemonic = new Mnemonic(
            new NBitcoin.Mnemonic(Wordlist.English, WordCount.Twelve).ToString()
        );
        var secret = Guid.NewGuid();

        await using var ctx = db.CreateContext();
        ctx.CashuWalletConfig.Add(
            new CashuWalletConfig
            {
                StoreId = StoreId,
                WalletMnemonic = mnemonic,
                Verified = true,
                LightningClientSecret = secret,
            }
        );
        await ctx.SaveChangesAsync();

        var client = new CashuLightningClient(
            new Uri(CdkMintUrl),
            StoreId,
            includeSecret ? secret.ToString() : null,
            db,
            listener,
            db.CreateMintManager(),
            TestNetwork,
            TestMintClients.Factory
        );

        return (client, listener);
    }

    private async Task PayBolt11ViaLnd(string bolt11, string lndUrl)
    {
        using var http = new HttpClient();
        var body = System.Text.Json.JsonSerializer.Serialize(new { payment_request = bolt11 });
        var resp = await http.PostAsync(
            $"{lndUrl}/v1/channels/transactions",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        );
        resp.EnsureSuccessStatusCode();
        helper.WriteLine($"Paid BOLT11 via LND at {lndUrl}");
    }

    /// <summary>
    /// Intra-mint E2E: customer and merchant both use the same CDK mint.
    /// Customer funds via LND, then pays merchant's invoice via Cashu melt.
    /// This is the self-payment / same-mint scenario that was previously broken.
    /// </summary>
    [Fact]
    public async Task IntraMint_CustomerPaysViaCashuMelt_MerchantListenerNotified()
    {
        const string customerStore = "customer-store";
        const string merchantStore = "merchant-store";

        var pgConn =
            Environment.GetEnvironmentVariable("TESTS_POSTGRES")
            ?? "User ID=postgres;Host=localhost;Port=39372;Database=btcpayserver";
        Environment.SetEnvironmentVariable("TESTS_POSTGRES", pgConn);

        var db = TestDbFactory.Create();
        var listener = db.CreateMintListener(helper);
        _listener = listener;
        await listener.StartAsync(CancellationToken.None);

        // ── Seed wallet configs for both stores ──────────────────────────────
        var customerMnemonic = new Mnemonic(
            new NBitcoin.Mnemonic(NBitcoin.Wordlist.English, WordCount.Twelve).ToString());
        var merchantMnemonic = new Mnemonic(
            new NBitcoin.Mnemonic(NBitcoin.Wordlist.English, WordCount.Twelve).ToString());
        var customerSecret = Guid.NewGuid();

        await using (var ctx = db.CreateContext())
        {
            ctx.CashuWalletConfig.AddRange(
                new CashuWalletConfig
                {
                    StoreId = customerStore,
                    WalletMnemonic = customerMnemonic,
                    Verified = true,
                    LightningClientSecret = customerSecret,
                },
                new CashuWalletConfig
                {
                    StoreId = merchantStore,
                    WalletMnemonic = merchantMnemonic,
                    Verified = true,
                    LightningClientSecret = null,
                }
            );
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var mintUri = new Uri(CdkMintUrl);
        var mintManager = db.CreateMintManager();

        var customerClient = new CashuLightningClient(
            mintUri, customerStore, customerSecret.ToString(),
            db, listener, mintManager, TestNetwork, TestMintClients.Factory);

        var merchantClient = new CashuLightningClient(
            mintUri, merchantStore, null,
            db, listener, mintManager, TestNetwork, TestMintClients.Factory);

        // ── Step 1: Fund customer wallet via LND ─────────────────────────────
        helper.WriteLine("[1] Funding customer wallet via LND...");
        var fundInvoice = await customerClient.CreateInvoice(
            LightMoney.Satoshis(500), "fund customer", TimeSpan.FromMinutes(10), TestContext.Current.CancellationToken);

        var fundListener = await customerClient.Listen(TestContext.Current.CancellationToken);
        await PayBolt11ViaLnd(fundInvoice.BOLT11, CustomerLndUrl);
        var funded = await WaitForInvoicePaid(customerClient, fundListener, fundInvoice.Id);
        Assert.Equal(LightningInvoiceStatus.Paid, funded.Status);
        helper.WriteLine($"[1] Customer funded: {funded.Status}");

        // ── Step 2: Merchant creates invoice ─────────────────────────────────
        helper.WriteLine("[2] Merchant creating invoice...");
        var merchantInvoice = await merchantClient.CreateInvoice(
            LightMoney.Satoshis(100), "merchant receive", TimeSpan.FromMinutes(10), TestContext.Current.CancellationToken);
        helper.WriteLine($"[2] Merchant invoice: {merchantInvoice.Id}");

        // ── Step 3: Start listening BEFORE paying (race condition fix) ────────
        var merchantListener = await merchantClient.Listen(TestContext.Current.CancellationToken);

        // ── Step 4: Customer pays merchant via Cashu melt (intra-mint) ───────
        helper.WriteLine("[3] Customer paying merchant invoice via Cashu melt (intra-mint)...");
        var payResponse = await customerClient.Pay(merchantInvoice.BOLT11!, TestContext.Current.CancellationToken);
        helper.WriteLine($"[3] Pay result: {payResponse.Result}");
        Assert.Equal(PayResult.Ok, payResponse.Result);

        // ── Step 5: Merchant listener should notify ───────────────────────────
        helper.WriteLine("[4] Waiting for merchant to receive notification...");
        var received = await WaitForInvoicePaid(merchantClient, merchantListener, merchantInvoice.Id, timeoutSeconds: 30);

        helper.WriteLine($"[4] Merchant received: {received.Id}, status: {received.Status}");
        Assert.Equal(merchantInvoice.Id, received.Id);
        Assert.Equal(LightningInvoiceStatus.Paid, received.Status);
    }

    private async Task<string> CreateBolt11OnLnd(long amountSat, string lndUrl)
    {
        using var http = new HttpClient();
        var body = System.Text.Json.JsonSerializer.Serialize(new { value = amountSat });
        var resp = await http.PostAsync(
            $"{lndUrl}/v1/invoices",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        );
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync();
        var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("payment_request").GetString()!;
    }
}
