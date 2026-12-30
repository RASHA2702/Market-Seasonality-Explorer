# Partner integration design (PROPOSED, kept for later)

> **2026-11-27:** you decided to build our own payment gateway for rupee collection ([own-gateway.md](own-gateway.md)).
> This design is kept for the day a licensed partner is wanted: for real money, or for the crypto side (liquidity,
> custody, screening). Nothing here is being built now.

How the gateway will work with a licensed partner, following the decisions in [decisions.md](decisions.md):
partner first (question 3), never holding crypto (questions 14 and 15), the partner's price lock (question 12),
and the partner screening wallets and handling the Travel Rule (questions 8 and 17). Nothing here is built yet
beyond the live-credential guard; the adapter waits for your partner choice (question 11).

## What changes from today's sandbox

The sandbox models the gateway buying crypto from an exchange and sending it from its own wallet. With a
partner, the partner does both, so two sandbox interfaces (`ILiquidityProvider`, `ICustodyProvider`) are
replaced by one:

```csharp
public interface IPaymentPartner
{
    string Name { get; }

    // A locked price: rate, the partner's fees and network fee, and when the lock expires.
    Task<PartnerQuote> QuoteAsync(PartnerQuoteRequest request, CancellationToken cancellationToken);

    // Creates the partner's order for one payment and returns where the customer pays:
    // a partner checkout URL, UPI or bank details, or a stablecoin deposit address.
    Task<PartnerOrder> CreateOrderAsync(PartnerOrderRequest request, CancellationToken cancellationToken);

    // Verifies the partner's webhook signature and turns its payload into gateway events:
    // payment received, held for review, crypto or INR delivered (with transaction hash), failed, refunded.
    PartnerWebhookResult ParseWebhook(string body, IReadOnlyDictionary<string, string> headers, DateTimeOffset now);

    // The partner's settlement report for one day. Built as ISettlementReportSource: the daily
    // reconciliation compares it with the books, matching movements by the partner's IDs.
    Task<SettlementReport> GetSettlementReportAsync(DateOnly day, CancellationToken cancellationToken);
}
```

Flows, in the build order from question 1:

| Flow | Customer pays | Merchant receives | Partner does |
|---|---|---|---|
| 1 | INR (UPI, card, netbanking, bank transfer) | Stablecoins in its own wallet | Collects INR, buys stablecoins, sends them to the merchant's wallet |
| 2 | Stablecoins | Stablecoins | Gives a deposit address, confirms receipt, forwards to the merchant's wallet |
| 3 | INR or stablecoins | INR in its bank account | Collects, converts if needed, pays out INR |

Other changes:

- **Merchant settlement settings** (built, in the sandbox): each merchant registers where it is paid: a wallet per network (screened
  when registered) or, for flow 3, a bank account. Payments go there, never to the gateway: an order
  pays out only to the merchant's active wallet for its network, and a payment settled in rupees (M9) only to the merchant's
  own registered account.
- **Ledger**: the gateway's books mirror what the partner reports (amounts collected, delivered, fees), in
  partner-clearing accounts, with no company wallet accounts. The daily reconciliation (built) compares the two.
- **Checkout**: the gateway's hosted page (built) keeps showing the order and its status; its Pay step hands over
  to the partner's payment page, UPI request or bank details from `CreateOrderAsync`, instead of the sandbox
  simulation.
- **Order states**: payment received, then delivered by the partner (with the transaction hash), then
  confirmed. Whether a held-for-review step fits between payment and delivery depends on the partner (see
  the questions below).
- **Compliance**: the gateway's own checks (country, KYC level, limits) still run before the customer is sent
  to pay; the partner's KYC, wallet screening and Travel Rule apply on its side.

## When a partner does not answer in time

This rule holds for every adapter, whichever port it implements (`Application/Ports`, a payment rail, the alert emails):

**A partner that does not answer in time is a failure. The adapter reports it as a `TimeoutException`, never as an
`OperationCanceledException`.** That one says something else: whoever asked has given up, because the customer left or
the gateway is stopping.

`HttpClient` breaks the rule by itself. It reports its own timeout as a `TaskCanceledException`, which is an
`OperationCanceledException`, so a slow partner looks like a gateway that is told to stop. An adapter that uses it sets a
timeout on every call and converts what comes out:

```csharp
try
{
    using var response = await client.SendAsync(request, cancellationToken);
    // ...
}
catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
{
    throw new TimeoutException("The partner did not answer in time.", exception);
}
```

Only the caller's own token can tell the two apart, so the filter asks that and not the exception. When the caller did
cancel, the exception goes through as it is.

The timeout has to cover the whole answer. With `HttpCompletionOption.ResponseHeadersRead`, `HttpClient.Timeout` ends at
the headers: a partner that stops halfway through its answer then keeps a background job waiting for good.

What the gateway does with a partner's failure (built):

- **Background work** logs it, leaves that payment, order or refund as it was, goes on with the others, and asks again on
  its next pass.
- **Screening** a customer or a wallet: the payment or the wallet waits for a person.
- **A check somebody waits for** (a payout account, a business, a payout a reviewer sends again): nothing is kept, and the
  answer is `503`, try again later.
- **A customer who is paying** is told that a charge could not be confirmed. For this, a payment rail answers
  `RailOutcome.Failed` when a payment is started or authenticated, instead of throwing.

**How often it asks.** A partner may charge for each check of a person, a business or an account. The gateway asks about one
merchant's business at most 10 times in 24 hours, and about one person's passport and visa at most 5 times. It has only one
question open at a time about each of them. A question that gets no answer is not counted. There is no such limit yet for payout accounts, nor one for
everybody together. Both are needed before a real partner is connected.

What the adapter has to take care of:

- **No answer does not mean that nothing happened.** The partner may have taken the money, and only its answer was lost.
  The gateway asks again with the same identifier (each port says which: the order, the payment, the payout's attempt, the
  refund's key). The adapter gives it to the partner as the idempotency key, so that asking again finds what was already
  done and does not do it twice.
- **The payout network's answer says whose payout it is.** After a lost answer, the same payout can be sent again to another
  account, because the merchant or a reviewer has changed it. The attempt is the same, so the partner still holds the first
  payout. The adapter returns that one with the beneficiary it goes to (`PayoutSent.BeneficiaryReference`, the reference the
  account got when it was checked), and never repeats the one it was just asked for. The gateway records what the answer says. A
  partner may refuse a repeated idempotency key when the details differ; the adapter then looks the first payout up.
- **The gateway's own net is not a reason to skip the rule.** Where the gateway catches a partner's failure, it lets a
  cancellation through only if its own token was cancelled (`Cancellation.IsCancellationBy`), so a timeout that an adapter
  forgot to convert does not stop a worker either. But the net is only in those places; every call goes through the adapter.
- **Each adapter has a test** against a server that takes the connection and never answers. The call ends in a
  `TimeoutException`; when the caller cancels first, it ends in an `OperationCanceledException`.

## Questions to ask each candidate

1. FIU-IND registration: the registered entity and its reference, to check against the official list.
2. Which INR methods (UPI, cards, netbanking, IMPS/NEFT/RTGS) and which coins and networks from question 13.
3. Settlement: stablecoins to a merchant's own wallet, and INR to a merchant's bank account?
4. **Can a paid order be held for your review before the crypto is sent?** If not, the gateway's review step
   (question 6) must happen before payment, and the partner's compliance decides after it.
5. Quote lock: how long, and what happens when the customer pays after it expires.
6. Customer KYC: done by the partner, and what the gateway receives back (status, level, references).
7. Wallet screening and Travel Rule on its transfers; data kept in India (question 9).
8. Webhooks: events, signature scheme, retries; and a daily settlement report: format, timing, the time zone of
   its day, and whether each line carries the same IDs as the webhooks (reconciliation matches on them).
9. Fees and minimum or maximum amounts per method, and what each check of a person, a business or an account costs.
10. A test environment: base URL, test API keys, test webhooks, test networks.
11. Idempotency keys: for how long one is remembered (a payout can wait days for a person), and what the answer is when it comes
    again with other details, such as another account.

## Settings you will provide once a partner is chosen

Set these as environment variables or in a secret store, **never in the repository and never in chat**
(`<partner>` is the adapter's name, for example `onmeta`):

```bash
export Gateway__Providers__<partner>__Environment=Test
export Gateway__Providers__<partner>__BaseUrl=<the partner's test API URL>
export Gateway__Providers__<partner>__ApiKey=<test API key>
export Gateway__Providers__<partner>__WebhookSecret=<test webhook signing secret>
```

In a cloud session I can request the key and secret through the secure credential form instead.

## The live-credential guard (built)

`LiveCredentialGuard` runs at startup and refuses any provider setting that could reach real money: an
environment other than `Test`, a base URL that is not one of the adapter's declared HTTPS test hosts, a key
that looks live (for example `sk_live_`, or the adapter's own live prefix), or settings for a provider with no
installed adapter. Its messages never include a key's value. Each adapter declares its test hosts and live key
prefixes in a `ProviderEnvironmentProfile`.
