using BTCPayServer.Plugins.Cashu.Data.enums;
using BTCPayServer.Plugins.Cashu.Data.Models;
using BTCPayServer.Plugins.Cashu.Services;
using BTCPayserver.Plugins.Cashu.Tests.Integration.E2E;
using BTCPayserver.Plugins.Cashu.Tests.Unit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using Xunit;

namespace BTCPayserver.Plugins.Cashu.Tests.Integration;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class RestoreServiceTests(MintFixture fixture, ITestOutputHelper output)
{
    private const string StoreId = "restore-test-store";

    /// <summary>
    /// A restore on an instance that has never used the mint must leave the restored proofs
    /// countable: the wallet page, the API balance and the spent-proof check all find a proof's
    /// mint through its keyset in MintKeys. The test has its own database, so no earlier test
    /// can have stored the mint's keysets.
    /// </summary>
    [Theory]
    [InlineData("cdk")]
    [InlineData("nutshell")]
    public async Task Restore_OnFreshInstance_StoresKeysetsOfRestoredProofs(string mintType)
    {
        var ct = TestContext.Current.CancellationToken;
        var mintUrl = mintType == "cdk" ? fixture.CdkMintUrl : fixture.NutshellMintUrl;
        var mnemonic = new Mnemonic(Wordlist.English, WordCount.Twelve).ToString();
        var minted = await PlaywrightTesterCashuUtils.MintWithMnemonicAsync(mnemonic, 100, mintUrl);

        var db = TestDbFactory.Create();
        var mintManager = new MintManager(db);
        var service = new RestoreService(NullLogger<RestoreService>.Instance, db, mintManager);
        await service.StartAsync(ct);
        RestoreStatus status;
        try
        {
            var jobId = service.QueueRestore(StoreId, [mintUrl], mnemonic);
            status = await WaitForRestoreAsync(service, jobId, ct);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
        output.WriteLine($"[{mintType}] minted {minted}, restore {status.Status}: {string.Join("; ", status.Errors)}");
        Assert.Equal(RestoreState.Completed, status.Status);

        await using var ctx = db.CreateContext();
        var proofs = await ctx.Proofs.AsNoTracking()
            .Where(p => p.StoreId == StoreId && p.Status == ProofState.Available)
            .ToListAsync(ct);
        var restored = proofs.Sum(p => (long)p.Amount);
        output.WriteLine($"[{mintType}] restored {proofs.Count} proofs, {restored} sat");
        Assert.InRange(restored, 1, minted);

        // the wallet page's lookup: available proofs -> keysets -> MintKeys -> mint
        var keysetIds = proofs.Select(p => p.Id).Distinct().ToList();
        var mintUrls = await ctx.MintKeys.AsNoTracking()
            .Where(mk => keysetIds.Contains(mk.KeysetId))
            .Select(mk => mk.Mint.Url)
            .Distinct()
            .ToListAsync(ct);
        Assert.Equal(new Uri(mintUrl).Host, new Uri(Assert.Single(mintUrls)).Host);

        // and the spent-proof check's lookup must place every restored keyset
        var map = await mintManager.MapKeysetIdsToMints(keysetIds);
        Assert.All(keysetIds, id =>
        {
            Assert.True(map.TryGetValue(id.ToString(), out var entry), $"keyset {id} not mapped");
            Assert.Equal("sat", entry.Unit);
        });
    }

    private static async Task<RestoreStatus> WaitForRestoreAsync(
        RestoreService service,
        string jobId,
        CancellationToken ct
    )
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            var status = service.GetRestoreStatus(jobId);
            if (status?.Status is RestoreState.Completed or RestoreState.CompletedWithErrors
                or RestoreState.Failed or RestoreState.Cancelled)
                return status;
            await Task.Delay(500, ct);
        }
        throw new TimeoutException($"Restore job {jobId} did not finish within 2 minutes");
    }
}
