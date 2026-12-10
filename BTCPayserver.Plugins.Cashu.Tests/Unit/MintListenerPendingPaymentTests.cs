using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BTCPayServer.Lightning;
using BTCPayServer.Plugins.Cashu.Data.Models;
using BTCPayServer.Plugins.Cashu.Data.enums;
using DotNut;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BTCPayserver.Plugins.Cashu.Tests.Unit;

public class MintListenerPendingPaymentTests(ITestOutputHelper output)
{
    private const string StoreId = "test-store";

    // The example proofs from NUT-00. Each Y is hash_to_curve(secret), worked out separately
    // from DotNut so that the test does not check DotNut against itself.
    private const string SpentSecret = "407915bc212be61a77e3e6d2aeb4c727980bda51cd06a6afc29e2861768a7837";
    private const string SpentC = "02bc9097997d81afb2cc7346b5e4345a9346bd2a506eb7958598a72f0cf85163ea";
    private const string SpentY = "02aad97535777fe006cd6a04df849cb2febea2a8cc138683c7dc401cd150ff11de";

    private const string UnspentSecret = "fe15109314e61d7756b0f8ee0f23a624acaa3f4e042f61433c728c7057b931be";
    private const string UnspentC = "029e8e5050b890a7d6c0968db16bc1d5d5fa040ea1de284f6ec69d61299f671059";
    private const string UnspentY = "02064f807a64de8bb592b0ab43c1c54aeb6a9f77204fe97a44d3f4b54599a952ab";

    [Theory]
    [InlineData("UNPAID")]
    [InlineData("EXPIRED")]
    public async Task FailedPayment_ChecksProofsByY_AndReleasesOnlyUnspentOnes(string quoteState)
    {
        await using var mint = new StubMint { QuoteState = quoteState };
        var db = TestDbFactory.Create();
        var paymentId = await SavePendingPayment(db, mint);

        using var listener = db.CreateMintListener(output);
        listener.TrackPendingPayment(paymentId);
        await listener.StartAsync(CancellationToken.None);
        await WaitUntil(async () => (await Load(db, paymentId)).QuoteState != "PENDING");
        await listener.StopAsync(CancellationToken.None);

        var checkedYs = Assert.Single(mint.StateChecks);
        Assert.Equal(new[] { UnspentY, SpentY }, checkedYs.Order());

        var payment = await Load(db, paymentId);
        Assert.Equal(quoteState, payment.QuoteState);
        Assert.Equal(ProofState.Spent, StatusOf(payment, SpentSecret));
        Assert.Equal(ProofState.Available, StatusOf(payment, UnspentSecret));
    }

    [Fact]
    public async Task FailedStateCheck_KeepsProofsReserved_AndIsRetried()
    {
        await using var mint = new StubMint { QuoteState = "UNPAID", FailStateChecks = true };
        var db = TestDbFactory.Create();
        var paymentId = await SavePendingPayment(db, mint);

        using var listener = db.CreateMintListener(output);
        listener.TrackPendingPayment(paymentId);
        await listener.StartAsync(CancellationToken.None);

        // runs do not overlap, so the first one has finished once the second reaches the mint
        await WaitUntil(() => Task.FromResult(mint.StateChecks.Count >= 2));
        var payment = await Load(db, paymentId);
        Assert.Equal("PENDING", payment.QuoteState);
        Assert.All(payment.Proofs, p => Assert.Equal(ProofState.Reserved, p.Status));

        mint.FailStateChecks = false;
        await WaitUntil(async () => (await Load(db, paymentId)).QuoteState != "PENDING");
        await listener.StopAsync(CancellationToken.None);

        payment = await Load(db, paymentId);
        Assert.Equal(ProofState.Spent, StatusOf(payment, SpentSecret));
        Assert.Equal(ProofState.Available, StatusOf(payment, UnspentSecret));
    }

    [Fact]
    public async Task PaymentStillInFlight_IsLeftAlone()
    {
        await using var mint = new StubMint { QuoteState = "PENDING" };
        var db = TestDbFactory.Create();
        var paymentId = await SavePendingPayment(db, mint);

        using var listener = db.CreateMintListener(output);
        listener.TrackPendingPayment(paymentId);
        await listener.StartAsync(CancellationToken.None);
        await WaitUntil(() => Task.FromResult(mint.QuoteChecks >= 2));
        await listener.StopAsync(CancellationToken.None);

        Assert.Empty(mint.StateChecks);
        var payment = await Load(db, paymentId);
        Assert.Equal("PENDING", payment.QuoteState);
        Assert.All(payment.Proofs, p => Assert.Equal(ProofState.Reserved, p.Status));
    }

    [Fact]
    public async Task SettledPayment_MarksProofsSpent_WithoutStateCheck()
    {
        await using var mint = new StubMint { QuoteState = "PAID" };
        var db = TestDbFactory.Create();
        var paymentId = await SavePendingPayment(db, mint);

        using var listener = db.CreateMintListener(output);
        listener.TrackPendingPayment(paymentId);
        await listener.StartAsync(CancellationToken.None);
        await WaitUntil(async () => (await Load(db, paymentId)).QuoteState != "PENDING");
        await listener.StopAsync(CancellationToken.None);

        Assert.Empty(mint.StateChecks);
        var payment = await Load(db, paymentId);
        Assert.Equal("PAID", payment.QuoteState);
        Assert.All(payment.Proofs, p => Assert.Equal(ProofState.Spent, p.Status));
    }

    private static async Task<Guid> SavePendingPayment(TestDbFactory db, StubMint mint)
    {
        var payment = new CashuLightningClientPayment
        {
            StoreId = StoreId,
            Mint = mint.Url,
            QuoteId = Guid.NewGuid().ToString(),
            QuoteState = "PENDING",
            PaymentHash = Guid.NewGuid().ToString("N"),
            Bolt11 = "lnbc...",
            Amount = LightMoney.Satoshis(9),
            CreatedAt = DateTimeOffset.UtcNow,
            Proofs = [ReservedProof(2, SpentSecret, SpentC), ReservedProof(8, UnspentSecret, UnspentC)],
        };
        await db.SaveAsync(payment);
        return payment.Id;
    }

    private static StoredProof ReservedProof(ulong amount, string secret, string c) => new(
        new Proof
        {
            Amount = amount,
            Id = new KeysetId("009a1f293253e41e"),
            Secret = new StringSecret(secret),
            C = new PubKey(c),
        },
        StoreId,
        ProofState.Reserved
    );

    private static async Task<CashuLightningClientPayment> Load(TestDbFactory db, Guid paymentId)
    {
        await using var ctx = db.CreateContext();
        return await ctx.LightningPayments.Include(p => p.Proofs)
            .SingleAsync(p => p.Id == paymentId, TestContext.Current.CancellationToken);
    }

    private static ProofState StatusOf(CashuLightningClientPayment payment, string secret) =>
        payment.Proofs.Single(p => ((StringSecret)p.Secret).Secret == secret).Status;

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition())
            await Task.Delay(100, timeout.Token);
    }

    /// <summary>
    /// In-process mint with just the two endpoints the reconciler needs. As in NUT-07, a value
    /// the mint has no record of is UNSPENT; only <see cref="SpentY"/> is SPENT.
    /// </summary>
    private sealed class StubMint : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        private volatile List<string[]> _stateChecks = [];
        private volatile int _quoteChecks;

        public StubMint()
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            }
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _loop = Task.Run(Loop);
        }

        public string Url { get; }
        public required string QuoteState { get; init; }
        public bool FailStateChecks { get; set; }
        public int QuoteChecks => _quoteChecks;

        /// <summary>The Ys of each state check received, in order.</summary>
        public IReadOnlyList<string[]> StateChecks => _stateChecks;

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                var ctx = await _listener.GetContextAsync();
                var (status, body) = Handle(ctx.Request);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                ctx.Response.Close(JsonSerializer.SerializeToUtf8Bytes(body), willBlock: false);
            }
        }

        private (int, object) Handle(HttpListenerRequest request)
        {
            // mint URLs get a trailing slash appended, so paths may start with two
            var path = request.Url!.AbsolutePath.TrimStart('/');
            if (path.StartsWith("v1/melt/quote/bolt11/"))
            {
                _quoteChecks++;
                return (200, new
                {
                    quote = path.Split('/').Last(),
                    amount = 9,
                    fee_reserve = 1,
                    state = QuoteState,
                    expiry = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
                });
            }

            if (path == "v1/checkstate")
            {
                var ys = JsonDocument.Parse(request.InputStream).RootElement.GetProperty("Ys")
                    .EnumerateArray().Select(y => y.GetString()!).ToArray();
                _stateChecks = [.. _stateChecks, ys];
                return FailStateChecks
                    ? (500, new { })
                    : (200, new { states = ys.Select(y => new { Y = y, state = y == SpentY ? "SPENT" : "UNSPENT" }) });
            }

            return (404, new { });
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            try { await _loop; } catch (Exception) { /* listener closed */ }
        }
    }
}
