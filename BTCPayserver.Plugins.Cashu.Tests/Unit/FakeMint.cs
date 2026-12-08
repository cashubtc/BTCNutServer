using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotNut;
using DotNut.ApiModels;
using NBitcoin.Secp256k1;

namespace BTCPayserver.Plugins.Cashu.Tests.Unit;

/// <summary>
/// In-process Cashu mint for deterministic wallet tests: one active "sat" keyset with a
/// configurable input fee, real BDHKE signatures with DLEQ proofs, and just the endpoints a
/// bolt11 melt needs (keys, keysets, melt quote, swap, melt). The lightning payment always
/// succeeds with no routing fee, so a melt returns inputs - input fee - amount as change.
/// </summary>
public sealed class FakeMint : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Dictionary<ulong, ECPrivKey> _privKeys = new();
    private readonly Keyset _keyset = new();
    private readonly ConcurrentDictionary<string, PostMeltQuoteBolt11Response> _quotes = new();

    public FakeMint(ulong inputFeePpk)
    {
        InputFeePpk = inputFeePpk;
        for (var i = 0; i <= 12; i++)
        {
            var amount = 1UL << i;
            var key = ECPrivKey.Create(RandomNumberGenerator.GetBytes(32));
            _privKeys[amount] = key;
            _keyset[amount] = key.CreatePubKey();
        }
        KeysetId = _keyset.GetKeysetId();

        var port = FreePort();
        Url = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(Url.ToString());
        _listener.Start();
        _loop = Task.Run(Loop);
    }

    public Uri Url { get; }
    public KeysetId KeysetId { get; }
    public ulong InputFeePpk { get; }

    /// <summary>Melt quote returned for any invoice.</summary>
    public ulong QuoteAmount { get; set; } = 10;
    public int QuoteFeeReserve { get; set; } = 3;

    /// <summary>
    /// Misbehaving mint: signs every swap output as a 1-sat proof, so the wallet gets back
    /// valid proofs worth far less than it requested.
    /// </summary>
    public bool SwapSignsEverythingAsOneSat { get; set; }

    /// <summary>Misbehaving mint: signs every swap output at twice the requested amount.</summary>
    public bool SwapSignsDoubleAmounts { get; set; }

    /// <summary>Misbehaving mint: returns this much more melt change than it owes.</summary>
    public ulong MeltExtraChange { get; set; }

    public List<PostSwapRequest> SwapRequests { get; } = new();
    public List<PostMeltRequest> MeltRequests { get; } = new();

    public ulong Fee(IEnumerable<Proof> inputs) => (inputs.Aggregate(0UL, (s, _) => s + InputFeePpk) + 999) / 1000;

    /// <summary>Issues a valid proof with a DLEQ proof, as the mint would after a mint or swap.</summary>
    public Proof IssueProof(ulong amount)
    {
        var secret = new StringSecret(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
        var r = ECPrivKey.Create(RandomNumberGenerator.GetBytes(32));
        var b = DotNut.Cashu.ComputeB_(secret.ToCurve(), r);
        var signature = Sign(amount, b);
        return new Proof
        {
            Amount = amount,
            Id = KeysetId,
            Secret = secret,
            C = DotNut.Cashu.ComputeC(signature.C_, r, _keyset[amount]),
            DLEQ = new DotNut.DLEQProof { E = signature.DLEQ!.E, S = signature.DLEQ.S, R = r },
        };
    }

    private BlindSignature Sign(ulong amount, ECPubKey b)
    {
        var k = _privKeys[amount];
        var (e, s) = DotNut.Cashu.ComputeProof(b, k, ECPrivKey.Create(RandomNumberGenerator.GetBytes(32)));
        return new BlindSignature
        {
            Amount = amount,
            Id = KeysetId,
            C_ = DotNut.Cashu.ComputeC_(b, k),
            DLEQ = new DotNut.DLEQProof { E = e, S = s },
        };
    }

    private static List<ulong> PowersOfTwo(ulong value)
    {
        var amounts = new List<ulong>();
        for (var bit = 63; bit >= 0; bit--)
            if ((value >> bit & 1) == 1)
                amounts.Add(1UL << bit);
        return amounts;
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch when (_cts.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }

            try
            {
                var (status, body) = Handle(ctx.Request);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                var bytes = Encoding.UTF8.GetBytes(body);
                await ctx.Response.OutputStream.WriteAsync(bytes);
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = 500;
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { detail = ex.Message, code = 0 }));
                await ctx.Response.OutputStream.WriteAsync(bytes);
            }
            finally
            {
                ctx.Response.Close();
            }
        }
    }

    private (int, string) Handle(HttpListenerRequest req)
    {
        var path = req.Url!.AbsolutePath.TrimEnd('/');
        string Body()
        {
            using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        switch (req.HttpMethod, path)
        {
            case ("GET", "/v1/keysets"):
                return Ok(new GetKeysetsResponse
                {
                    Keysets =
                    [
                        new GetKeysetsResponse.KeysetItemResponse
                        {
                            Id = KeysetId, Unit = "sat", Active = true, InputFee = InputFeePpk,
                        },
                    ],
                });

            case ("GET", "/v1/keys"):
            case ("GET", _) when path == $"/v1/keys/{KeysetId}":
                return Ok(new GetKeysResponse
                {
                    Keysets =
                    [
                        new GetKeysResponse.KeysetItemResponse
                        {
                            Id = KeysetId, Unit = "sat", Active = true, InputFeePpk = InputFeePpk, Keys = _keyset,
                        },
                    ],
                });

            case ("POST", "/v1/melt/quote/bolt11"):
                {
                    var quote = new PostMeltQuoteBolt11Response
                    {
                        Quote = Guid.NewGuid().ToString("N"),
                        Amount = QuoteAmount,
                        FeeReserve = QuoteFeeReserve,
                        State = "UNPAID",
                        Expiry = (int)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
                    };
                    _quotes[quote.Quote] = quote;
                    return Ok(quote);
                }

            case ("GET", _) when path.StartsWith("/v1/melt/quote/bolt11/"):
                return _quotes.TryGetValue(path["/v1/melt/quote/bolt11/".Length..], out var known)
                    ? Ok(known)
                    : Error("unknown quote");

            case ("POST", "/v1/swap"):
                {
                    var request = JsonSerializer.Deserialize<PostSwapRequest>(Body())!;
                    lock (SwapRequests) SwapRequests.Add(request);
                    var inputTotal = request.Inputs.Aggregate(0UL, (s, p) => s + p.Amount);
                    var outputTotal = request.Outputs.Aggregate(0UL, (s, o) => s + o.Amount);
                    if (inputTotal - Fee(request.Inputs) != outputTotal)
                        return Error($"unbalanced swap: inputs {inputTotal}, fee {Fee(request.Inputs)}, outputs {outputTotal}");
                    var signatures = request.Outputs
                        .Select(o => Sign(SwapSignsEverythingAsOneSat ? 1UL : SwapSignsDoubleAmounts ? o.Amount * 2 : o.Amount, o.B_))
                        .ToArray();
                    return Ok(new PostSwapResponse { Signatures = signatures });
                }

            case ("POST", "/v1/melt/bolt11"):
                {
                    var request = JsonSerializer.Deserialize<PostMeltRequest>(Body())!;
                    lock (MeltRequests) MeltRequests.Add(request);
                    if (!_quotes.TryGetValue(request.Quote, out var quote))
                        return Error("unknown quote");
                    var inputTotal = request.Inputs.Aggregate(0UL, (s, p) => s + p.Amount);
                    var fee = Fee(request.Inputs);
                    if (inputTotal < fee + quote.Amount)
                        return Error($"insufficient inputs: {inputTotal}, needs {fee + quote.Amount}");
                    // NUT-08: return the overpayment on the blank outputs, in order (no routing fee here)
                    var changeAmounts = PowersOfTwo(inputTotal - fee - quote.Amount + MeltExtraChange);
                    var outputs = request.Outputs ?? [];
                    quote.Change = changeAmounts.Take(outputs.Length)
                        .Select((amount, i) => Sign(amount, outputs[i].B_))
                        .ToArray();
                    quote.State = "PAID";
                    quote.PaymentPreimage = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                    return Ok(quote);
                }

            default:
                return Error($"fake mint: no route for {req.HttpMethod} {path}", 404);
        }
    }

    private static (int, string) Ok<T>(T body) => (200, JsonSerializer.Serialize(body));

    private static (int, string) Error(string detail, int status = 400) =>
        (status, JsonSerializer.Serialize(new { detail, code = 10000 }));

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _listener.Close();
        try { await _loop; } catch { /* listener shut down */ }
    }
}
