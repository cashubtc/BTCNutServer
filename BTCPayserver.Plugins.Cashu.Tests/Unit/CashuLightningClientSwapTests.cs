using BTCPayServer.Lightning;
using BTCPayServer.Plugins.Cashu.Data.enums;
using BTCPayServer.Plugins.Cashu.Data.Models;
using BTCPayServer.Plugins.Cashu.Lightning;
using DotNut;
using Microsoft.EntityFrameworkCore;
using NBitcoin;
using Xunit;
using Mnemonic = DotNut.NBitcoin.BIP39.Mnemonic;

namespace BTCPayserver.Plugins.Cashu.Tests.Unit;

/// <summary>
/// The pre-melt swap in CashuLightningClient.Pay, against an in-process mint: whether it is
/// skipped when its outputs could not fund the melt, and what is persisted when a swap the
/// mint has already processed yields proofs that cannot fund it.
/// </summary>
public class CashuLightningClientSwapTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string StoreId = "swap-test-store";

    // Every TestDbFactory database gets its own Npgsql pool whose idle connections stay open,
    // and the unit suite already peaks close to postgres' default max_connections (100).
    // Tests run sequentially (xunit.runner.json), so closing idle pooled connections around
    // these tests is safe and keeps them from pushing the suite over the limit.
    public ValueTask InitializeAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }

    // any valid BOLT11: the fake mint ignores the invoice and quotes its own amount,
    // the client only parses it for the payment hash (so the network must match: mainnet)
    private const string Bolt11 =
        "lnbc10u1p5w6vggsp5gn5xhswgn5299w6elu2z0vzjxhf9hwd6pwjcgfwphaxunyu0dx6spp5a60trrhce2u6tzqjwjczem8rpdesgzkawcqg2xqaesz2kd50z4uqhp5uwcvgs5clswpfxhm7nyfjmaeysn6us0yvjdexn9yjkv3k7zjhp2sxq9z0rgqcqpnrzjqw22kc09xj0dm65ew5h5r003vtn72eyzchdgjag66l0yhwdudfmuzrwvesqq8qgqqgqqqqqqqqqqzhsq2q9qxpqysgq955gcfr95wwz0ehtnk3xraatkyhj88z44ku7yqutnwnt3gkh82jxehvdff7n2js2p54jgpvg6dmwmq8t9d8x05j63mqjrsr4cwd4lpcpnc39ru";

    private async Task<(CashuLightningClient client, TestDbFactory db)> Setup(FakeMint mint, params ulong[] proofAmounts)
    {
        var db = TestDbFactory.Create();
        var secret = Guid.NewGuid();
        await using (var ctx = db.CreateContext())
        {
            ctx.CashuWalletConfig.Add(new CashuWalletConfig
            {
                StoreId = StoreId,
                WalletMnemonic = new Mnemonic(new NBitcoin.Mnemonic(Wordlist.English, WordCount.Twelve).ToString()),
                Verified = true,
                LightningClientSecret = secret,
            });
            ctx.Proofs.AddRange(proofAmounts.Select(a => new StoredProof(mint.IssueProof(a), StoreId, ProofState.Available)));
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var client = new CashuLightningClient(
            mint.Url, StoreId, secret.ToString(), db, db.CreateMintListener(output), db.CreateMintManager(), Network.Main);
        return (client, db);
    }

    private static async Task<List<StoredProof>> Proofs(TestDbFactory db, ProofState state)
    {
        await using var ctx = db.CreateContext();
        return await ctx.Proofs.AsNoTracking()
            .Where(p => p.StoreId == StoreId && p.Status == state)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Review case: at 1000 ppk a 16-sat proof covers a 13-sat target directly, and the excess
    /// (2) beats the swap fee (1), but the swap's 8/4/2/1 proofs are worth only 11 after their
    /// own input fees. The swap must be skipped and the 16-sat proof melted directly.
    /// </summary>
    [Fact]
    public async Task Pay_SwapOutputsCannotFundMelt_MeltsDirectlyWithoutSwapping()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mint = new FakeMint(inputFeePpk: 1000) { QuoteAmount = 10, QuoteFeeReserve = 3 };
        var (client, db) = await Setup(mint, 16);

        var response = await client.Pay(Bolt11, ct);
        output.WriteLine($"{response.Result} {response.ErrorDetail} fee {response.Details?.FeeAmount}");

        Assert.Equal(PayResult.Ok, response.Result);
        Assert.Empty(mint.SwapRequests);
        var melt = Assert.Single(mint.MeltRequests);
        Assert.Equal([16UL], melt.Inputs.Select(p => p.Amount));

        // 16 in, 1 sat input fee, 10 to the invoice: 5 comes back as change, the fee is 1
        Assert.Equal(LightMoney.Satoshis(1), response.Details?.FeeAmount);
        Assert.Equal([16UL], (await Proofs(db, ProofState.Spent)).Select(p => p.Amount));
        Assert.Equal(5UL, (await Proofs(db, ProofState.Available)).Aggregate(0UL, (s, p) => s + p.Amount));
        Assert.Empty(await Proofs(db, ProofState.Reserved));
        await using var ctx = db.CreateContext();
        var payment = await ctx.LightningPayments.AsNoTracking().SingleAsync(p => p.StoreId == StoreId, ct);
        Assert.Equal("PAID", payment.QuoteState);
        Assert.Equal(LightMoney.Satoshis(1), payment.FeeAmount);
    }

    /// <summary>
    /// The swap is worthwhile and the mint processes it, but returns proofs worth less than
    /// requested (every output signed as 1 sat, worthless at 1000 ppk), so the melt cannot be
    /// funded. The swap's result must be committed - the input spent, every returned proof
    /// available - and the payment must fail cleanly without a melt. Once the wallet is funded,
    /// retrying the same invoice succeeds, and GetPayment must report that settled attempt
    /// rather than the failed one recorded for the same payment hash.
    /// </summary>
    [Fact]
    public async Task Pay_SwapReturnsProofsThatCannotFundMelt_KeepsSwapResultAndRetryIsReported()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mint = new FakeMint(inputFeePpk: 1000)
        {
            QuoteAmount = 20,
            QuoteFeeReserve = 2,
            SwapSignsEverythingAsOneSat = true,
        };
        var (client, db) = await Setup(mint, 64);

        var response = await client.Pay(Bolt11, ct);
        output.WriteLine($"{response.Result} {response.ErrorDetail}");

        Assert.Equal(PayResult.Error, response.Result);
        Assert.Contains("swap", response.ErrorDetail);
        var swap = Assert.Single(mint.SwapRequests);
        Assert.Empty(mint.MeltRequests);

        // 64 - 1 sat fee = 63 requested as 32/16/8/4/2/1; the mint signed each as 1 sat
        Assert.Equal([64UL], (await Proofs(db, ProofState.Spent)).Select(p => p.Amount));
        var available = await Proofs(db, ProofState.Available);
        Assert.Equal(swap.Outputs.Length, available.Count);
        Assert.All(available, p => Assert.Equal(1UL, p.Amount));
        Assert.Empty(await Proofs(db, ProofState.Reserved));
        var balance = await client.GetBalance(ct);
        Assert.Equal(LightMoney.Satoshis(available.Count), balance.OffchainBalance.Local);

        await using (var ctx = db.CreateContext())
        {
            var payment = await ctx.LightningPayments.AsNoTracking().SingleAsync(p => p.StoreId == StoreId, ct);
            Assert.Equal("UNPAID", payment.QuoteState);
            Assert.Null(payment.FeeAmount);

            // fund the wallet (as if a payment were received) and let the mint behave
            ctx.Proofs.Add(new StoredProof(mint.IssueProof(32), StoreId, ProofState.Available));
            await ctx.SaveChangesAsync(ct);
        }
        mint.SwapSignsEverythingAsOneSat = false;

        var retry = await client.Pay(Bolt11, ct);
        output.WriteLine($"retry: {retry.Result} {retry.ErrorDetail} fee {retry.Details?.FeeAmount}");
        Assert.Equal(PayResult.Ok, retry.Result);

        await using var check = db.CreateContext();
        var attempts = await check.LightningPayments.AsNoTracking()
            .Where(p => p.StoreId == StoreId).ToListAsync(ct);
        Assert.Equal(2, attempts.Count);
        Assert.Single(attempts.Select(p => p.PaymentHash).Distinct());
        var settled = Assert.Single(attempts, p => p.QuoteState == "PAID");
        Assert.Single(attempts, p => p.QuoteState == "UNPAID");

        var reported = await client.GetPayment(settled.PaymentHash, ct);
        Assert.Equal(LightningPaymentStatus.Complete, reported.Status);
        Assert.False(string.IsNullOrEmpty(settled.Preimage));
        Assert.Equal(settled.Preimage, reported.Preimage);
        Assert.Equal(retry.Details?.FeeAmount, reported.Fee);
        Assert.Equal(settled.FeeAmount, reported.Fee);
    }

    /// <summary>
    /// The pre-check must not suppress a swap that can fund the melt: with no fees, 8+8+8
    /// overshoots a 22-sat target, swaps to 16+8 and melts those.
    /// </summary>
    [Fact]
    public async Task Pay_SwapOutputsCanFundMelt_StillSwaps()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mint = new FakeMint(inputFeePpk: 0) { QuoteAmount = 20, QuoteFeeReserve = 2 };
        var (client, db) = await Setup(mint, 8, 8, 8);

        var response = await client.Pay(Bolt11, ct);
        output.WriteLine($"{response.Result} {response.ErrorDetail} fee {response.Details?.FeeAmount}");

        Assert.Equal(PayResult.Ok, response.Result);
        Assert.Single(mint.SwapRequests);
        var melt = Assert.Single(mint.MeltRequests);
        Assert.Equal([8UL, 16UL], melt.Inputs.Select(p => p.Amount).Order());
        Assert.Equal(LightMoney.Satoshis(0), response.Details?.FeeAmount);
        Assert.Equal(4UL, (await Proofs(db, ProofState.Available)).Aggregate(0UL, (s, p) => s + p.Amount));
        Assert.Empty(await Proofs(db, ProofState.Reserved));
    }

    /// <summary>
    /// A paid melt must be committed even if the mint returns more change than it owes: the
    /// fee arithmetic runs after the mint has spent the inputs, so a throw there would roll back
    /// the payment and leave the spent proof available. 16 in at 1000 ppk for a 10-sat invoice
    /// owes 5 change; the mint returns 7 (three blank outputs fit 4+2+1).
    /// </summary>
    [Fact]
    public async Task Pay_MintReturnsTooMuchChange_CommitsPaymentWithZeroFee()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mint = new FakeMint(inputFeePpk: 1000)
        {
            QuoteAmount = 10,
            QuoteFeeReserve = 3,
            MeltExtraChange = 2,
        };
        var (client, db) = await Setup(mint, 16);

        var response = await client.Pay(Bolt11, ct);
        output.WriteLine($"{response.Result} {response.ErrorDetail} fee {response.Details?.FeeAmount}");

        Assert.Equal(PayResult.Ok, response.Result);
        Assert.Single(mint.MeltRequests);
        Assert.Equal(LightMoney.Satoshis(0), response.Details?.FeeAmount);
        Assert.Equal([16UL], (await Proofs(db, ProofState.Spent)).Select(p => p.Amount));
        Assert.Equal(7UL, (await Proofs(db, ProofState.Available)).Aggregate(0UL, (s, p) => s + p.Amount));
        Assert.Empty(await Proofs(db, ProofState.Reserved));
        await using var ctx = db.CreateContext();
        var payment = await ctx.LightningPayments.AsNoTracking().SingleAsync(p => p.StoreId == StoreId, ct);
        Assert.Equal("PAID", payment.QuoteState);
        Assert.Equal(LightMoney.Satoshis(0), payment.FeeAmount);
    }

    /// <summary>
    /// A processed swap must not make Pay throw even if the mint returns more value than it was
    /// given (every output signed at twice its amount): the swap fee is then zero, not negative,
    /// and the payment completes and is committed.
    /// </summary>
    [Fact]
    public async Task Pay_SwapReturnsMoreThanItsInputs_CompletesWithoutThrowing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mint = new FakeMint(inputFeePpk: 0)
        {
            QuoteAmount = 20,
            QuoteFeeReserve = 2,
            SwapSignsDoubleAmounts = true,
        };
        var (client, db) = await Setup(mint, 8, 8, 8);

        var response = await client.Pay(Bolt11, ct);
        output.WriteLine($"{response.Result} {response.ErrorDetail} fee {response.Details?.FeeAmount}");

        Assert.Equal(PayResult.Ok, response.Result);
        Assert.Single(mint.SwapRequests);
        Assert.Single(mint.MeltRequests);
        Assert.Empty(await Proofs(db, ProofState.Reserved));
        Assert.Equal(3, (await Proofs(db, ProofState.Spent)).Count(p => p.Amount == 8));
        await using var ctx = db.CreateContext();
        var payment = await ctx.LightningPayments.AsNoTracking().SingleAsync(p => p.StoreId == StoreId, ct);
        Assert.Equal("PAID", payment.QuoteState);
        Assert.NotNull(payment.FeeAmount);
        Assert.True(payment.FeeAmount >= LightMoney.Zero);
        Assert.Equal(payment.FeeAmount, response.Details?.FeeAmount);
    }

    /// <summary>
    /// With several attempts for one payment hash, GetPayment reports the settled attempt even
    /// when a later one failed, otherwise the latest attempt. Rows are inserted so that the
    /// insertion order disagrees with the expected answer.
    /// </summary>
    [Fact]
    public async Task GetPayment_SeveralAttempts_PrefersPaidThenLatest()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = TestDbFactory.Create();
        var now = DateTimeOffset.UtcNow;
        CashuLightningClientPayment Attempt(string hash, string state, TimeSpan age, string preimage = "") => new()
        {
            StoreId = StoreId,
            Mint = "https://mint.test",
            QuoteId = Guid.NewGuid().ToString(),
            QuoteState = state,
            PaymentHash = hash,
            Bolt11 = "lnbc...",
            Amount = LightMoney.Satoshis(50),
            CreatedAt = now - age,
            Preimage = preimage,
        };
        await using (var ctx = db.CreateContext())
        {
            ctx.LightningPayments.Add(Attempt("settled", "UNPAID", TimeSpan.Zero));
            await ctx.SaveChangesAsync(ct);
            ctx.LightningPayments.Add(Attempt("settled", "PAID", TimeSpan.FromMinutes(5), preimage: "aa11"));
            await ctx.SaveChangesAsync(ct);
            ctx.LightningPayments.Add(Attempt("unsettled", "UNPAID", TimeSpan.FromMinutes(5)));
            await ctx.SaveChangesAsync(ct);
            ctx.LightningPayments.Add(Attempt("unsettled", "PENDING", TimeSpan.Zero));
            await ctx.SaveChangesAsync(ct);
        }
        var client = new CashuLightningClient(
            new Uri("https://mint.test"), StoreId, null, db, db.CreateMintListener(output), db.CreateMintManager(), Network.Main);

        var settled = await client.GetPayment("settled", ct);
        Assert.Equal(LightningPaymentStatus.Complete, settled.Status);
        Assert.Equal("aa11", settled.Preimage);

        var unsettled = await client.GetPayment("unsettled", ct);
        Assert.Equal(LightningPaymentStatus.Pending, unsettled.Status);
    }
}
