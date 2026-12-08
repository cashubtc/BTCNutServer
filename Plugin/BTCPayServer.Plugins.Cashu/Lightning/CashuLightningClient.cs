using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Lightning;
using BTCPayServer.Plugins.Cashu.Data;
using BTCPayServer.Plugins.Cashu.Data.enums;
using BTCPayServer.Plugins.Cashu.Data.Models;
using BTCPayServer.Plugins.Cashu.Services;
using BTCPayServer.Plugins.Cashu.Wallets;
using DotNut;
using DotNut.Abstractions;
using DotNut.Abstractions.Handlers;
using DotNut.ApiModels;
using Microsoft.EntityFrameworkCore;
using NBitcoin;

namespace BTCPayServer.Plugins.Cashu.Lightning;

public class CashuLightningClient(
    Uri mintUrl,
    string storeId,
    string? secret,
    CashuDbContextFactory dbContextFactory,
    MintListener mintListener,
    MintManager mintManager,
    Network network)
    : ILightningClient
{
    public string DisplayName => "Cashu";

    public override string ToString()
    {
        return secret is null
            ? $"type=cashu;mint-url={mintUrl};store-id={storeId};"
            : $"type=cashu;mint-url={mintUrl};store-id={storeId};secret={secret};";
    }

    /// <summary>
    /// Throws an NotSupportedException which is accepted by
    /// BTCPayServer and means we don't support LightningNodeInformation
    ///
    /// Previous logic throws InvalidOperationException if Mint is not available.
    /// </summary>
    public async Task<LightningNodeInformation> GetInfo(CancellationToken cancellation = default)
    {
        var info = await Wallet
            .Create()
            .WithMint(mintUrl)
            .WithKeysetSync(false)
            .GetInfo(false, cancellation);

        if (!info.IsSupportedWebSocket().Supported)
        {
            throw new InvalidOperationException("Mint doesn't support WebSockets!");
        }

        var mintingInfo = info.IsSupportedMintMelt(4);

        if (mintingInfo.Disabled)
        {
            throw new InvalidOperationException("Minting for this mint is disabled!");
        }

        if (mintingInfo.Methods.All(i => i.Unit != "sat"))
        {
            throw new InvalidOperationException("Mint doesn't support sat unit!");
        }

        if (mintingInfo.Methods.All(i => i.Method != "bolt11"))
        {
            throw new InvalidOperationException("Mint doesn't support bolt11!");
        }

        throw new NotSupportedException();
    }

    public async Task<LightningInvoice> CreateInvoice(LightMoney amount, string description, TimeSpan expiry,
        CancellationToken cancellation = default)
    {

        await mintManager.GetOrCreateMint(mintUrl.ToString());

        await using var db = dbContextFactory.CreateContext();
        var walletConfig = db.CashuWalletConfig.Single(w => w.StoreId == storeId);
        using var wallet = Wallet
            .Create()
            .WithMint(mintUrl)
            .WithMnemonic(walletConfig.WalletMnemonic)
            .WithCounter(new DbCounter(dbContextFactory, storeId));

        var satAmount =
            decimal.ToUInt64(
                decimal.Round(
                    amount.ToUnit(LightMoneyUnit.Satoshi),
                    MidpointRounding.AwayFromZero
                )
            );

        var mintHandler = await wallet
            .CreateMintQuote()
            .WithAmount(satAmount)
            .WithUnit("sat")
            .WithDescription(description)
            .ProcessAsyncBolt11(cancellation);
        var quote = mintHandler.GetQuote();

        if (quote.Amount.HasValue && quote.Amount.Value != satAmount)
            throw new InvalidOperationException(
                $"Mint returned mismatched amount: requested {satAmount} sat, got {quote.Amount.Value} sat");

        if (!BOLT11PaymentRequest.TryParse(quote.Request, out var bolt11, network))
        {
            throw new InvalidOperationException($"Failed to parse BOLT11 from mint quote: {quote.Request}");
        }

        var invoiceId = bolt11!.PaymentHash?.ToString()
            ?? throw new Exception("BOLT11 missing payment hash");

        var outputs = mintHandler.GetOutputs();
        var invoice = new CashuLightningClientInvoice
        {
            StoreId = storeId,
            Mint = mintUrl.ToString().TrimEnd('/'),
            QuoteId = quote.Quote,
            InvoiceId = invoiceId,
            KeysetId = outputs[0].BlindedMessage.Id,
            Amount = quote.Amount.HasValue ? LightMoney.Satoshis((long)quote.Amount.Value) : amount,
            Bolt11 = quote.Request,
            QuoteState = quote.State ?? "UNPAID",
            Created = DateTimeOffset.UtcNow,
            Expiry = quote.Expiry is not null
                ? DateTimeOffset.FromUnixTimeSeconds(quote.Expiry.Value)
                : bolt11.ExpiryDate,
            OutputData = outputs
        };

        db.LightningInvoices.Add(invoice);
        await db.SaveChangesAsync(cancellation);

        // Fire-and-forget: WS subscription is a real-time optimization, not required for invoice creation.
        // Using CancellationToken.None so BTCPay's 5s timeout doesn't kill the WS handshake.
        _ = mintListener.SubscribeQuoteAsync(invoice.Mint, invoice.QuoteId, CancellationToken.None);

        return invoice.ToLightningInvoice();
    }

    public async Task<LightningInvoice> CreateInvoice(CreateInvoiceParams createInvoiceRequest,
        CancellationToken cancellation = default)
    {
        return await CreateInvoice(createInvoiceRequest.Amount, createInvoiceRequest.Description,
            createInvoiceRequest.Expiry, cancellation);
    }

    public async Task<LightningInvoice> GetInvoice(string invoiceId,
        CancellationToken cancellation = default)
    {
        await using var db = dbContextFactory.CreateContext();
        var payment = await db.LightningInvoices
            .FirstOrDefaultAsync(p => p.InvoiceId == invoiceId && p.StoreId == storeId, cancellation);

        return payment?.ToLightningInvoice();
    }

    public async Task<LightningInvoice> GetInvoice(uint256 paymentHash,
        CancellationToken cancellation = default)
    {
        return await GetInvoice(paymentHash.ToString(), cancellation);
    }

    public async Task<ILightningInvoiceListener> Listen(CancellationToken cancellation = default)
    {
        var listener = new CashuListener(mintListener, storeId, mintUrl.ToString().TrimEnd('/'));

        // Deliver any invoices that were paid before this listener was registered.
        // This handles fast same-mint payments that complete before BTCPay calls Listen().
        await using var db = dbContextFactory.CreateContext();
        var missed = await db.LightningInvoices
            .Where(i => i.StoreId == storeId
                     && i.Mint == mintUrl.ToString().TrimEnd('/')
                     && i.QuoteState == "ISSUED"
                     && i.Proofs!.Any())
            .ToListAsync(cancellation);

        foreach (var invoice in missed)
            listener.Deliver(invoice.ToLightningInvoice());

        return listener;
    }

    public Task<LightningInvoice[]> ListInvoices(CancellationToken cancellation = default)
    {
        return ListInvoices(new ListInvoicesParams(), cancellation);
    }

    public async Task<LightningInvoice[]> ListInvoices(ListInvoicesParams request,
        CancellationToken cancellation = default)
    {
        await using var db = dbContextFactory.CreateContext();
        var invoices = db.LightningInvoices
            .Where(s => s.StoreId == storeId);

        // it seems like blink plugin also doesn't support offset

        if (request.PendingOnly is true)
        {
            invoices = invoices.Where(i =>
                i.QuoteState == "PAID" ||
                (i.QuoteState == "UNPAID" && i.Expiry > DateTimeOffset.UtcNow));
        }

        var invoiceList = await invoices.ToListAsync(cancellation);
        return invoiceList.Select(i => i.ToLightningInvoice()).ToArray();
    }

    public async Task<LightningPayment> GetPayment(string paymentHash,
        CancellationToken cancellation = default)
    {
        await using var db = dbContextFactory.CreateContext();
        // an invoice can have several attempts (a failed one, then a successful retry):
        // report the settled one if any, otherwise the latest
        var payment = await db.LightningPayments
            .Where(p => p.PaymentHash == paymentHash && p.StoreId == storeId)
            .OrderByDescending(p => p.QuoteState == "PAID")
            .ThenByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.Id)
            .FirstOrDefaultAsync(cancellation);
        return payment?.ToLightningPayment();
    }

    public Task<LightningPayment[]> ListPayments(CancellationToken cancellation = default)
    {
        return ListPayments(new ListPaymentsParams(), cancellation);
    }

    public async Task<LightningPayment[]> ListPayments(ListPaymentsParams request,
        CancellationToken cancellation = default)
    {
        await using var db = dbContextFactory.CreateContext();
        var payments = db.LightningPayments.Where(p => p.StoreId == storeId);

        if (request.IncludePending is false)
            payments = payments.Where(p => p.QuoteState == "PAID");

        var paymentList = await payments.ToListAsync(cancellation);
        return paymentList.Select(p => p.ToLightningPayment()).ToArray();
    }



    public async Task<LightningNodeBalance> GetBalance(CancellationToken cancellation = default)
    {
        await using var db = dbContextFactory.CreateContext();
        var wallet = Wallet.Create().WithMint(mintUrl);
        var keysets = await wallet.GetKeysets(false, cancellation);
        var keysetIdStrings = keysets.Select(k => k.Id).ToList();
        var amount = db.Proofs
            .Where(p => p.StoreId == storeId
                        && p.Status == ProofState.Available
                        && keysetIdStrings.Contains(p.Id))
            .Select(p => p.Amount).AsEnumerable()
            .Sum();

        return new LightningNodeBalance
        {
            OffchainBalance = new OffchainBalance
            {
                Local = LightMoney.Satoshis(amount)
            }
        };
    }

    public Task<PayResponse> Pay(PayInvoiceParams payParams,
        CancellationToken cancellation = default)
    {
        // blink plugin does the same
        return Pay(null, payParams, cancellation);
    }

    public async Task<PayResponse> Pay(string bolt11, PayInvoiceParams payParams,
        CancellationToken cancellation = default)
    {
        var payLock = mintListener.GetPayLock(storeId);
        await payLock.WaitAsync(cancellation);
        try
        {
            return await PayLockedAsync(bolt11, cancellation);
        }
        finally
        {
            payLock.Release();
        }
    }

    private async Task<PayResponse> PayLockedAsync(string bolt11, CancellationToken cancellation)
    {
        await using var db = dbContextFactory.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync(cancellation);
        var config = await db.CashuWalletConfig.SingleOrDefaultAsync(w => w.StoreId == storeId);
        if (config == null)
            throw new InvalidOperationException($"Could not fetch cashu wallet config for storeId: {storeId}");
        if (secret == null || !Guid.TryParse(secret, out var parsed) || parsed != config.LightningClientSecret)
        {
            throw new InvalidOperationException("Invalid or null lightning client secret!");
        }
        // create melt quote 
        using var wallet = Wallet
            .Create()
            .WithMint(mintUrl)
            .WithMnemonic(config.WalletMnemonic)
            .WithCounter(new DbCounter(dbContextFactory, storeId));

        const string unit = "sat";
        // only the quote is used from this handler; the empty blank-output list stops the
        // builder deriving fee-reserve outputs (and advancing the counter) that would go unused.
        // The melt handler is built below, once the blank outputs are known.
        var quote = (await wallet
            .CreateMeltQuote()
            .WithUnit(unit)
            .WithBlankOutputs(new List<OutputData>())
            .WithInvoice(bolt11)
            .ProcessAsyncBolt11(cancellation)).GetQuote();

        if (!BOLT11PaymentRequest.TryParse(bolt11, out var bolt11Parsed, network))
            throw new Exception($"Failed to parse BOLT11: {bolt11}");
        var paymentHash = bolt11Parsed!.PaymentHash?.ToString()
            ?? throw new Exception("BOLT11 missing payment hash");

        // save payment record before touching proofs
        var payment = new CashuLightningClientPayment
        {
            StoreId = storeId,
            Mint = mintUrl.ToString().TrimEnd('/'),
            QuoteId = quote.Quote,
            QuoteState = "PENDING",
            PaymentHash = paymentHash,
            Bolt11 = bolt11,
            Amount = LightMoney.Satoshis((long)quote.Amount),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.LightningPayments.Add(payment);
        await db.SaveChangesAsync(cancellation);
        mintListener.TrackPendingPayment(payment.Id);

        var api = await wallet.GetMintApi(cancellation);
        var keysets = await wallet.GetKeysets(false, cancellation);
        var keysetIds = keysets.Select(k => k.Id).ToHashSet();
        var keysetFees = keysets.ToDictionary(k => k.Id, k => k.InputFee ?? 0UL);
        var dbProofs = db.Proofs
            .Where(p => p.StoreId == storeId && p.Status == ProofState.Available)
            .ToList()
            .Where(p => keysetIds.Contains(p.Id))
            .ToList();
        var dotNutProofs = dbProofs.Select(p => p.ToDotNutProof()).ToList();
        var proofMap = dbProofs
            .Zip(dotNutProofs, (dbProof, proof) => (dbProof, proof))
            .ToDictionary(x => x.proof, x => x.dbProof);

        var baseTarget = quote.Amount + (ulong)quote.FeeReserve;
        // First pass: select proofs accounting for fees
        var sendResponse = await wallet.SelectProofsToSend(
            dotNutProofs, baseTarget, true, cancellation);
        // Add the actual input fee to the target so the mint's fee check passes
        var inputFee = sendResponse.Send.ComputeFee(keysetFees);
        var targetAmount = baseTarget + inputFee;
        // Re-select if the first pass doesn't cover the full target + input fees
        var selectedTotal = sendResponse.Send.Aggregate(0UL, (acc, p) => acc + p.Amount);
        if (selectedTotal < targetAmount)
        {
            sendResponse = await wallet.SelectProofsToSend(
                dotNutProofs, targetAmount, true, cancellation);
            inputFee = sendResponse.Send.ComputeFee(keysetFees);
            targetAmount = baseTarget + inputFee;
            selectedTotal = sendResponse.Send.Aggregate(0UL, (acc, p) => acc + p.Amount);
        }

        // the selector returns no proofs when the balance cannot cover the target; nothing
        // has been reserved or sent to the mint yet, so drop the payment record and fail cleanly
        if (sendResponse.Send.Count == 0 || selectedTotal < targetAmount)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return new PayResponse
            {
                Result = PayResult.Error,
                ErrorDetail = $"Insufficient balance: payment needs {targetAmount} sat " +
                              "including fee reserve and input fees"
            };
        }

        foreach (var proof in sendResponse.Send)
        {
            proofMap[proof].Status = ProofState.Reserved;
            proofMap[proof].CashuLightningClientPaymentId = payment.Id;
        }
        await db.SaveChangesAsync(cancellation);

        var meltInputs = sendResponse.Send;
        var reservedProofs = sendResponse.Send.Select(p => proofMap[p]).ToList();

        // Derive blanks before spending any swap inputs. Swap fees and retained
        // proofs can only reduce the amount the mint will need to return.
        var changeBound = checked(selectedTotal - inputFee - quote.Amount);
        var capacity = DotNut.Abstractions.Utils.CalculateNumberOfBlankOutputs(changeBound);
        var outputs = capacity == 0 ? [] :
            await wallet.CreateOutputs(Enumerable.Repeat(1UL, capacity), unit, cancellation);
        ulong swapFee = 0;
        if (selectedTotal > targetAmount)
        {
            var denominationLoss = selectedTotal - targetAmount;
            var swapFeeEstimate = sendResponse.Send.ComputeFee(keysetFees);

            if (denominationLoss > swapFeeEstimate
                && await SwapOutputsCanFundMeltAsync(selectedTotal - swapFeeEstimate))
            {
                var swapped = await wallet.Swap()
                    .FromInputs(sendResponse.Send)
                    .ProcessAsync(cancellation);

                var split = await wallet.SelectProofsToSend(swapped, baseTarget, true, cancellation);

                foreach (var proof in sendResponse.Send)
                    proofMap[proof].Status = ProofState.Spent;

                if (split.Send.Count == 0)
                {
                    // the mint has spent the swap inputs, so keep the swap's result even though
                    // its proofs cannot fund the melt (e.g. the mint returned fewer or smaller
                    // proofs than requested): inputs stay spent, every swapped proof becomes
                    // available, and nothing is sent to melt. Not cancellable, like
                    // CommitUnsettledPaymentAsync - dropping this state would strand the proofs.
                    db.Proofs.AddRange(StoredProof.FromBatch(swapped, storeId, ProofState.Available));
                    payment.QuoteState = "UNPAID";
                    await db.SaveChangesAsync(CancellationToken.None);
                    await tx.CommitAsync(CancellationToken.None);
                    return new PayResponse
                    {
                        Result = PayResult.Error,
                        ErrorDetail = "The mint's swap returned proofs that cannot cover the payment " +
                                      "after input fees; they were kept in the wallet"
                    };
                }

                // the mint has processed the swap, so this must not throw: a mint returning more
                // than it was given would make the fee negative - treat that as no swap fee
                var swappedTotal = swapped.Aggregate(UInt128.Zero, (sum, p) => sum + p.Amount);
                swapFee = swappedTotal >= selectedTotal ? 0 : (ulong)(selectedTotal - swappedTotal);
                var toMeltStored = StoredProof
                    .FromBatch(split.Send, storeId, ProofState.Reserved, payment.Id).ToList();
                db.Proofs.AddRange(toMeltStored);
                if (split.Keep.Count > 0)
                    db.Proofs.AddRange(StoredProof.FromBatch(split.Keep, storeId, ProofState.Available));
                await db.SaveChangesAsync(cancellation);

                meltInputs = split.Send;
                reservedProofs = toMeltStored;
            }
        }

        var meltTotal = meltInputs.Aggregate(0UL, (sum, p) => checked(sum + p.Amount));
        // The mint can return any excess left after input fees and the invoice.
        var maxChange = checked(meltTotal - meltInputs.ComputeFee(keysetFees) - quote.Amount);
        var outputCount = DotNut.Abstractions.Utils.CalculateNumberOfBlankOutputs(maxChange);
        var blankOutputs = outputs.Take(outputCount).ToList();
        payment.BlankOutputs = blankOutputs;
        var handler = new MeltHandlerBolt11(wallet, quote, blankOutputs);

        // NUT-05 melts can settle asynchronously: the mint may answer with PENDING while the
        // lightning payment is in flight, and may still fail it afterwards. Only the quote state
        // decides - anything else stays PENDING for MintListener.CheckPendingPaymentsAsync
        // to reconcile against the mint (it releases or spends the reserved proofs and
        // restores change from the blank outputs).
        List<Proof> changeProofs;
        PostMeltQuoteBolt11Response meltQuote;
        try
        {
            changeProofs = await handler.Melt(meltInputs, cancellation);
            meltQuote = await api.CheckMeltQuote<PostMeltQuoteBolt11Response>(
                "bolt11", quote.Quote, cancellation);
        }
        catch
        {
            // the melt may well have reached the mint - never assume it failed
            return await CommitUnsettledPaymentAsync(PayResult.Unknown);
        }

        if (meltQuote.State != "PAID")
        {
            return await CommitUnsettledPaymentAsync(
                meltQuote.State is "UNPAID" or "EXPIRED" ? PayResult.Error : PayResult.Unknown);
        }

        foreach (var stored in reservedProofs)
            stored.Status = ProofState.Spent;
        if (changeProofs.Count > 0)
            db.Proofs.AddRange(StoredProof.FromBatch(changeProofs, storeId, ProofState.Available));

        // the mint has paid the invoice and spent the inputs, and only the commit below records
        // that, so nothing here may throw. The fee is what the wallet spent beyond the invoice;
        // a mint returning more change than it could owe would make it negative - record zero.
        var change = changeProofs.Aggregate(Int128.Zero, (sum, p) => sum + p.Amount);
        var spentBeyondInvoice = (Int128)meltTotal + swapFee - change - quote.Amount;
        var fee = LightMoney.Satoshis((long)Int128.Clamp(spentBeyondInvoice, 0, long.MaxValue));
        payment.QuoteState = "PAID";
        payment.PaidAt = DateTimeOffset.UtcNow;
        payment.Preimage = meltQuote.PaymentPreimage ?? string.Empty;
        payment.FeeAmount = fee;
        await db.SaveChangesAsync(cancellation);
        await tx.CommitAsync(cancellation);

        return new PayResponse
        {
            Result = PayResult.Ok,
            Details = new() { FeeAmount = fee }
        };

        // A swap only helps if its outputs can still fund the melt after their own input fees:
        // with high keyset fees, small swap outputs may be worth less than the proofs they
        // replace. DotNut splits the swapped amount into the active keyset's denominations,
        // so predict those proofs and run the same selection the melt will make on them.
        async Task<bool> SwapOutputsCanFundMeltAsync(ulong swapAmount)
        {
            var keysetId = await wallet.GetActiveKeysetId(unit, cancellation);
            var keyset = keysetId is null ? null : await wallet.GetKeys(keysetId, true, false, cancellation);
            if (keysetId is null || keyset is null)
                return false;
            var predicted = DotNut.Abstractions.Utils.SplitToProofsAmounts(swapAmount, keyset.Keys)
                .Select(amount => new Proof
                {
                    Amount = amount,
                    Id = keysetId,
                    Secret = new StringSecret(Guid.NewGuid().ToString())
                })
                .ToList();
            var selection = await wallet.SelectProofsToSend(predicted, baseTarget, true, cancellation);
            return selection.Send.Count > 0;
        }

        // commits the reservation (payment PENDING, inputs Reserved) so the reconciler owns
        // the outcome. not cancellable - dropping this state would strand the proofs.
        async Task<PayResponse> CommitUnsettledPaymentAsync(PayResult result)
        {
            await db.SaveChangesAsync(CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
            return new PayResponse { Result = result };
        }
    }

    public Task<PayResponse> Pay(string bolt11, CancellationToken cancellation = default)
    {
        return Pay(bolt11, new PayInvoiceParams(), cancellation);
    }

    /*
     * ============= *
     * Not supported *
     * ============= *
     */


    public Task<OpenChannelResponse> OpenChannel(OpenChannelRequest openChannelRequest,
        CancellationToken cancellation = default)
    {
        throw new NotSupportedException();
    }

    public Task<BitcoinAddress> GetDepositAddress(CancellationToken cancellation = default)
    {
        throw new NotSupportedException();
    }

    public Task<ConnectionResult> ConnectTo(NodeInfo nodeInfo,
        CancellationToken cancellation = default)
    {
        throw new NotSupportedException();
    }

    public Task CancelInvoice(string invoiceId, CancellationToken cancellation = default)
    {
        throw new NotSupportedException();
    }

    public Task<LightningChannel[]> ListChannels(CancellationToken cancellation = default)
    {
        throw new NotSupportedException();
    }
}
