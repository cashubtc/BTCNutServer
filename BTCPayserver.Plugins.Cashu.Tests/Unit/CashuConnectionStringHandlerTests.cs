using BTCPayServer.Plugins.Cashu.Lightning;
using BTCPayServer.Plugins.Cashu.Services;
using NBitcoin;
using Xunit;

namespace BTCPayserver.Plugins.Cashu.Tests.Unit;

public class CashuConnectionStringHandlerTests
{
    private static CashuLightningConnectionStringHandler CreateHandler()
    {
        var db = TestDbFactory.Create();
        var listener = db.CreateMintListener();
        var manager = new MintManager(db);
        return new CashuLightningConnectionStringHandler(db, listener, manager, TestMintClients.Factory);
    }

    [Fact]
    public void Create_MissingMintUrl_ReturnsNullWithError()
    {
        var handler = CreateHandler();

        var client = handler.Create("type=cashu;store-id=store1", Network.RegTest, out var error);

        Assert.Null(client);
        Assert.NotNull(error);
        Assert.Contains("Mint url", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Create_MissingStoreId_ReturnsNullWithError()
    {
        var handler = CreateHandler();

        var client = handler.Create(
            "type=cashu;mint-url=https://mint.test/",
            Network.RegTest,
            out var error
        );

        Assert.Null(client);
        Assert.NotNull(error);
        Assert.Contains("Store Id", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("http://mint.test/")]
    [InlineData("https://mint.test/")]
    public void Create_HttpMintUrl_ReturnsClient(string mintUrl)
    {
        var handler = CreateHandler();

        var client = handler.Create(
            $"type=cashu;mint-url={mintUrl};store-id=store1",
            Network.RegTest,
            out var error
        );

        Assert.NotNull(client);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("maybe")]
    public void Create_LegacyAllowInsecure_IsIgnored(string value)
    {
        var handler = CreateHandler();

        var client = handler.Create(
            $"type=cashu;mint-url=http://mint.test/;store-id=store1;allowinsecure={value}",
            Network.RegTest,
            out var error
        );

        Assert.NotNull(client);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("ftp://mint.test/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not-a-url")]
    public void Create_InvalidMintUrl_ReturnsError(string mintUrl)
    {
        var handler = CreateHandler();

        var client = handler.Create(
            $"type=cashu;mint-url={mintUrl};store-id=store1",
            Network.RegTest,
            out var error
        );

        Assert.Null(client);
        Assert.NotNull(error);
    }

    [Fact]
    public void Create_ValidHttps_ReturnsClientAndNoError()
    {
        var handler = CreateHandler();

        var client = handler.Create(
            "type=cashu;mint-url=https://mint.test/;store-id=store1",
            Network.RegTest,
            out var error
        );

        Assert.NotNull(client);
        Assert.Null(error);
        Assert.IsType<CashuLightningClient>(client);
    }

    [Fact]
    public void Create_WithSecret_ClientToStringIncludesSecret()
    {
        var handler = CreateHandler();
        var secret = Guid.NewGuid().ToString();

        var client = handler.Create(
            $"type=cashu;mint-url=https://mint.test/;store-id=store1;secret={secret}",
            Network.RegTest,
            out var error
        );

        Assert.NotNull(client);
        Assert.Null(error);
        Assert.Contains(secret, client.ToString());
    }

    [Fact]
    public void Create_WithoutSecret_ClientToStringExcludesSecretKey()
    {
        var handler = CreateHandler();

        var client = handler.Create(
            "type=cashu;mint-url=https://mint.test/;store-id=store1",
            Network.RegTest,
            out var error
        );

        Assert.NotNull(client);
        Assert.Null(error);
        Assert.DoesNotContain("secret=", client.ToString());
    }

    [Fact]
    public void ClientToString_WithSecret_ContainsAllParts()
    {
        var handler = CreateHandler();
        var secret = Guid.NewGuid().ToString();

        var client = (CashuLightningClient)
            handler.Create(
                $"type=cashu;mint-url=https://mint.test/;store-id=mystore;secret={secret}",
                Network.RegTest,
                out _
            )!;

        var str = client.ToString();
        Assert.Contains("type=cashu", str);
        Assert.Contains("mint-url=", str);
        Assert.Contains("store-id=mystore", str);
        Assert.Contains($"secret={secret}", str);
    }

    [Fact]
    public void ClientToString_WithoutSecret_NoSecretPart()
    {
        var handler = CreateHandler();

        var client = (CashuLightningClient)
            handler.Create(
                "type=cashu;mint-url=https://mint.test/;store-id=mystore",
                Network.RegTest,
                out _
            )!;

        var str = client.ToString();
        Assert.Contains("type=cashu", str);
        Assert.Contains("store-id=mystore", str);
        Assert.DoesNotContain("secret=", str);
    }
}
