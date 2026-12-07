using System;
using System.Net.Http;
using DotNut.Abstractions;
using DotNut.Api;

namespace BTCPayServer.Plugins.Cashu.CashuAbstractions;

public class CashuHttpClientFactory(IHttpClientFactory httpClientFactory)
{
    public const string ClientName = "CashuMint";

    public CashuHttpClient Create(string mintUrl)
    {
        var uri = new Uri(mintUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Mint URL must use HTTP or HTTPS.", nameof(mintUrl));

        var client = httpClientFactory.CreateClient(ClientName);
        client.BaseAddress = uri;
        return new CashuHttpClient(client, true);
    }

    public IWalletBuilder CreateWallet(string mintUrl) =>
        Wallet.Create().WithMint(Create(mintUrl), true);
}
