using System;
using AngleSharp.Common;
using BTCPayServer.Lightning;
using BTCPayServer.Plugins.Cashu.CashuAbstractions;
using BTCPayServer.Plugins.Cashu.Data;
using BTCPayServer.Plugins.Cashu.Services;
using NBitcoin;

namespace BTCPayServer.Plugins.Cashu.Lightning;

public class CashuLightningConnectionStringHandler(
    CashuDbContextFactory dbContextFactory,
    MintListener mintListener,
    MintManager mintManager,
    CashuHttpClientFactory clientFactory)
    : ILightningConnectionStringHandler
{
    public ILightningClient? Create(string connectionString, Network network, out string? error)
    {
        var kv = LightningConnectionStringHelper.ExtractValues(connectionString, out var type);
        if (type != "cashu")
        {
            error = null;
            return null;
        }

        if (!kv.TryGetValue("mint-url", out var url))
        {
            error = "Mint url expected";
            return null;
        }

        if (!kv.TryGetValue("store-id", out var storeId))
        {
            error = "Store Id expected";
            return null;
        }

        var secret = kv.GetOrDefault("secret", null);

        // trailing / is required, otherwise HttpClient's BaseAddress drops the last path segment
        // when resolving relative endpoints (e.g. https://mint.minibits.cash/Bitcoin + v1/info)
        if (!Uri.TryCreate(url.EndsWith('/') ? url : url + "/", UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            error = "Mint url must be an absolute HTTP or HTTPS URL";
            return null;
        }

        error = null;
        return new CashuLightningClient(uri, storeId, secret, dbContextFactory, mintListener, mintManager, network, clientFactory);
    }
}
