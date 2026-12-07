using BTCPayServer.Configuration;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Cashu;
using BTCPayServer.Plugins.Cashu.CashuAbstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayserver.Plugins.Cashu.Tests;

internal static class TestMintClients
{
    private static readonly ServiceProvider Services = CreateServices(string.Join(";",
        new Uri(Environment.GetEnvironmentVariable("TEST_CDK_MINT_URL") ?? "http://localhost:3338").Authority,
        new Uri(Environment.GetEnvironmentVariable("TEST_NUTSHELL_MINT_URL") ?? "http://localhost:3339").Authority));

    public static CashuHttpClientFactory Factory => Services.GetRequiredService<CashuHttpClientFactory>();

    public static ServiceProvider CreateServices(string? exceptions = null)
    {
        var options = new BTCPayServerOptions();
        options.LoadArgs(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["network"] = "regtest",
            ["ssrfexceptions"] = exceptions
        }).Build(), new Logs());
        var services = new ServiceCollection();
        services.AddSingleton(options);
        new CashuPlugin().Execute(services);
        return services.BuildServiceProvider();
    }
}
