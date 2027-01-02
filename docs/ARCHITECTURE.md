# Architecture

## Principles

1. **No real money until the business is ready for it.** The build is sandbox-only and refuses to
   start with `Gateway:Mode=Production` or `Gateway:AllowRealFundsMovement=true`.
2. **Money is exact.** `decimal` everywhere, every amount at its asset's scale, and every rounding
   has an explicit direction.
3. **Every movement is double-entry.** The ledger balances separately for every asset and is append-only.
4. **Fail closed.** A screening outage holds an order for a person; an unknown wallet risk is never
   treated as low; a late or wrong payment is refunded, not converted at a stale price.
5. **At-least-once outside, exactly-once inside.** Providers retry webhooks and clients retry requests,
   so webhook events, order creation and every provider call are idempotent.
6. **Partners and networks behind interfaces.** Each external party is a port in `Application/Ports`. The
   sandbox implements them all; a real adapter (payment network or bank, exchange, custodian, KYC vendor)
   implements the same interface. The rupee collection is moving in-house ([own-gateway.md](own-gateway.md)):
   the payment processor becomes ours, and only the networks under it stay behind ports. What every adapter has to do
   when its partner does not answer in time is in [partner-integration.md](partner-integration.md#when-a-partner-does-not-answer-in-time).

## Components

| Port | Sandbox implementation | Real-world counterpart |
|---|---|---|
| `IPriceFeed` | Fixed illustrative prices for 14 fiat currencies and 6 crypto assets | Exchange or FX rate feeds |
| `IFiatPaymentProvider` | The gateway's own processor (default), or the earlier simulated partner with signed webhooks | The processor stays ours; a partner would be a different provider behind the same port |
| `IPaymentRail` | A simulated card network, a simulated UPI network, a simulated netbanking network and a simulated bank transfer network, test instruments only | A card network or acquirer; the UPI network through a sponsor bank; the customer's own bank, reached through the partner |
| `IPaymentAttemptStore` | In memory | PostgreSQL |
| `ILiquidityProvider` | Fills at the sandbox market price | Exchange or OTC desk |
| `ICustodyProvider` | Format-checks addresses, fakes broadcasts | Custodian or self-custody wallet service |
| `ICustomerDirectory` | Five seeded test customers | KYC vendor |
| `IBusinessVerifier` | Eight published test businesses | KYB vendor, which holds the papers |
| `IPersonVerifier` | Made-up people, by a published rule for the numbers of their passports and visas | Verification company, which holds the papers |
| `IWalletMailer` | Sends nothing: gives the mail back for the app to show, and takes only made-up addresses | Mail service |
| `IWalletScreening` | Three special addresses | Blockchain-analytics vendor |
| Stores | In memory | PostgreSQL (`db/migrations`) |

## Order lifecycle (on-ramp)

| From | To | When |
|---|---|---|
| AwaitingFiatPayment | FiatReceived | Fiat captured before the deadline, exact amount and currency |
| AwaitingFiatPayment | RefundPending | Payment late, or for a different amount or currency |
| AwaitingFiatPayment | Expired | Payment window elapsed without payment |
| Expired | RefundPending | A payment arrives after expiry |
| FiatReceived | ReadyToSettle | Screening approves |
| FiatReceived | ComplianceReview | Screening needs a person (or the screening provider is down) |
| FiatReceived, ComplianceReview | ComplianceRejected | Screening or a reviewer rejects; the money is held |
| ComplianceReview | ReadyToSettle | A reviewer approves |
| ComplianceRejected | Frozen | A reviewer freezes the money and records the reference of the report filed |
| Frozen | RefundPending | A reviewer releases the money, with a reason (for example an authority's instruction) |
| ReadyToSettle | CryptoPurchased | The exchange fills |
| CryptoPurchased | CryptoSent | The transfer is broadcast, once the merchant falls due (`settlementDueAt`, fixed when the crypto was bought; at once on the standard schedule) |
| CryptoSent | Completed | Required confirmations reached |
| ReadyToSettle, CryptoPurchased, CryptoSent | Failed | Unrecoverable provider problem; manual handling |
| RefundPending | Refunded | The refund is issued |

Completed, Refunded and Failed are terminal. The same transitions are stored in
`gateway.order_transition`; a unit test fails if the C# and SQL versions differ.

## Money rules

- Fiat scale comes from ISO 4217 (list published 2026-01-01, embedded in `Domain/Assets/iso4217.csv`).
- Fees the gateway collects round **up**; crypto it delivers rounds **down**, so it never promises a
  fraction it cannot pay.
- Order limits are in the pivot currency (USD by default) so they mean the same in every currency.
- Prices carry `observedAt` and `availableAt`; a quote never uses a price before it was available or
  older than `MaximumPriceAgeSeconds` (30 s by default).

### Worked example (sandbox prices)

10,000 INR into USDC on Ethereum, 1.5% fee, 18% GST on the fee, 0.5% spread, INR→USD 0.0118:

| Step | Value |
|---|---|
| Service fee: 10,000 × 1.5%, rounded up to paise | 150.00 INR |
| GST on the fee: 150 × 18%, rounded up to paise, charged on top of the fee | 27.00 INR |
| Converted: 10,000 − 150 − 27 | 9,823.00 INR |
| Customer rate: 0.0118 × (1 − 0.5%) | 0.011741 USDC per INR |
| Bought for the customer: 9,823 × 0.011741, rounded down to 6 decimals | 115.331843 USDC |
| Network fee charged | 1.500000 USDC |
| Delivered | 113.831843 USDC |

GST is a working assumption pending the accountant: 18% of the service fee (`Gateway:Pricing:GstBasisPoints`, 0 charges
none), on top of the fee so the merchant pays the fee plus the GST, rounded up to the smallest unit, and not charged on the
spread. The quote shows the fee and the GST as separate figures, and the figures always add up:
paid = fee + GST + converted. Quotes made before this change carry no GST.

A merchant can be given its own fee terms (by a reviewer, or in `Gateway:ApiKeys:Clients:N:Fees` for a merchant kept in the
settings): a percentage in place of the gateway's, a fixed fee and a minimum fee in rupees, each replacing only its own part of the
gateway's rules. The fee is then the percentage, rounded
up, plus the fixed fee, and never less than the minimum; GST is charged on that whole fee. The terms reach the quote through the
merchant directory (`MerchantDirectory`), are applied once, when the quote is made, and are marked on the quote's pricing version
(`sandbox-2/acme`), so every payment can be traced to the rules that priced it. The fixed and the minimum fee are in rupees: a
payment priced in another currency pays the percentage only, and a payment in crypto converts them at the quote's market rate.

A merchant reads its books from the ledger, which does not change. Every journal entry belongs to a payment (an order or a payment
in crypto) and every payment to a merchant, so the lines of an entry on five accounts (`payable_to_merchants`,
`receivable_from_merchants`, `service_fees`, `gst_payable` and `network_fee_recovery`) are that merchant's; the gateway's own
margin (`spread`, `fx_gain_loss`) is not shown. `MerchantBooks` (in the domain, with no I/O) turns those lines into movements
(`SettlementDue`, `SettlementSent`, `ServiceFee`, `Gst`, `NetworkFee`, `Refund`, `Chargeback`, `ChargebackReversed`, `Other`) and
works out the balances and a statement from them: what is waiting to settle is the payable account's credits less its debits, and
what is owed is the receivable account's debits less its credits. The `IMerchantLedger` port lists a merchant's entries (in
PostgreSQL by joining `ledger.journal_entry` to the merchant's `gateway.payment_order` and `gateway.crypto_payment` rows, so there
is no new column or table) and the entries that touch a merchant's accounts but belong to no merchant, which the reviewer's check
reports. Nothing is stored beside the ledger, so a balance can only be what the entries say. A payment in crypto settled in
stablecoins is posted in two steps (below), so what is held for the merchant shows as waiting to settle until it is sent.

A merchant is paid on a **payout schedule** (`Gateway:Settlement:Schedule`, and a merchant's own `SettlementSchedule`, laid over the
gateway's the way its fee terms are). `Immediate` pays as soon as the stablecoins are bought; `Daily` pays at the first cut-off (a
time of day in UTC) at or after the purchase, plus a delay of 0 to 30 days. The rule is `SettlementSchedule.DueAt` in the domain
(no I/O) and `SettlementSchedules` in the application gives the schedule a merchant is on. The time a payment falls due is worked
out once and stored on it as `SettlementDueAt`, so a later change to a schedule moves only payments made after it: on a card or UPI
order when the crypto is bought (the order waits in `CryptoPurchased`), and on a payment in a stablecoin on the gateway's first
look at it once it is ready to settle. Both refuse to be sent before that time (`SETTLEMENT_NOT_DUE`), and the database holds the
same rules (migrations 027 and 028, guards OR003 to OR008). The worker's sweep looks at every waiting payment on each run and
does nothing, and saves nothing, until the time comes. `GET /v1/balance` gives `nextSettlementAt`, the earliest time among the
merchant's waiting payments; it is read apart from the books, so the two can disagree for a moment around a payout. A payment
in crypto settled in rupees (M9) is sold and paid at once and is not scheduled. A payment still waiting cannot be refunded or
disputed, because both need a completed order (compliance backlog A16).

What a merchant owes is taken out of its settlements. The rule is `SettlementSetOff.Calculate` in the domain (no I/O): given what
the merchant owes in the currency the customer paid, the settlement in crypto and the payment's market rate, it says how much
crypto is kept back and how much debt that repays (the debt at the rate rounded down when the settlement covers it, otherwise the
whole settlement and what it is worth rounded up, never more than was owed). `OnRampService` (card and UPI orders) and
`CryptoPaymentService` (payments in a stablecoin) apply it on the payment's first look once it is due, under the lock
`OrderLockKeys.Refunds(clientId)` that also serialises the merchant's refunds and disputes, so a debt is taken by one payment only.
The decision is saved on the payment (`set_off`, a JSONB column on `gateway.payment_order` and `gateway.crypto_payment`) before
anything is sent, also when it takes nothing, and the send is for `AmountToSend`, the settlement less what was taken, so a retry
after a failure sends the same amount. A settlement taken whole moves the payment straight to `Completed`
(`SETTLED_BY_SET_OFF`). The postings are `SettlementSetOffPostings` in the domain: `SETTLEMENT_SET_OFF` debits what is payable to the
merchant and credits what it owes, each against the clearing account `assets:merchant_set_off_clearing` in its own asset, and
`SETTLEMENT_CLOSED` keeps the quoted network fee when nothing is sent; `CRYPTO_SENT` pays out only the rest and records the
transfer for what was really sent, so the custody partner's report still matches. The database refuses a set-off that changes, one
written at any other time than while the payment waits to be sent, one that takes more than the settlement or is in the wrong
assets, and a send or a close that does not match it (migrations 029 and 030, guards OR009 to OR012). The refund limit reads
`IMerchantLedger.OwedAsync`, the same figure the balance shows, so disputes count toward it.

A merchant that owes and has nothing to take it from is flagged to a reviewer. `IMerchantLedger.ListOwingAsync` lists the merchants
that owe (in PostgreSQL one grouped query over the receivable account, joined to the merchants' orders and payments in crypto, so no
merchant's history is read), `MerchantBooks.OwedSince` works out from a merchant's entries when its present debt began, and
`MerchantAccountService.ListOwingAsync` puts them together with `NextSettlementDueAsync`, the one that has owed longest first. The
reviewer's `GET /v1/review/merchants/owing` and `MerchantDebtAlertChecks` read it; the alert only reads the merchants with no payment
waiting, and so does not read the others' histories. Nothing is stored beside the ledger. The console reads the same list and marks a
merchant with the alert's own rule (nothing waiting, and owed `MerchantOwesAfterDays` or more) on the server's clock; the setting
reaches the page in the status response (`alerts.merchantOwesAfterDays`). The reviewer's ledger check (`merchantsAddUp`,
`unattributedEntries`) is shown beside the ledger's own balance.

## Ledger postings for that order

| Entry | Debit | Credit |
|---|---|---|
| FIAT_RECEIVED | psp_clearing 10,000.00 INR | funds_held_for_customers 10,000.00 INR |
| CRYPTO_PURCHASED | funds_held_for_customers 150.00 INR | service_fees 150.00 INR |
| | funds_held_for_customers 27.00 INR | gst_payable 27.00 INR |
| | funds_held_for_customers 9,823.00 INR | liquidity_provider 9,823.00 INR |
| | hot_wallet 115.911400 USDC | payable_to_merchants 115.331843 USDC |
| | | spread 0.579557 USDC |
| CRYPTO_SENT | payable_to_merchants 115.331843 USDC | hot_wallet 113.831843 USDC |
| | | network_fee_recovery 1.500000 USDC |
| | network_fees 0.0004 ETH | hot_wallet 0.0004 ETH |

Each entry balances per asset. After completion `funds_held_for_customers` is zero in INR and `payable_to_merchants` is
zero in USDC. A payment made in a stablecoin is booked in the same way in two steps: `CRYPTO_SETTLEMENT_DUE`, when the time the
merchant falls due is fixed, debits `funds_held_for_customers` for the whole deposit and credits `service_fees`, `gst_payable` and
`payable_to_merchants` (what the merchant is sent plus the network fee recovered from it); `CRYPTO_SENT`, when the merchant is
paid, debits `payable_to_merchants`, credits `network_fee_recovery` and the hot wallet, and books what the network charged for the
send as `network_fees`, with the same amount out of the hot wallet in the network's own asset. `gst_payable` is a liability: the GST is owed to the tax authority, so it is neither the gateway's revenue
nor customer money. With no GST the line is simply not posted. A refund the gateway makes itself happens before the
purchase, when no fee has been taken, so there is no fee or GST to reverse. A refund a merchant makes after it was paid
(milestone M3) is booked when the network has returned the money: `receivable_from_merchants` (what the merchant now owes
the gateway) is debited and the processor's clearing account credited. The fee and its GST are kept, with no credit note,
as a working assumption the accountant has to confirm (compliance backlog D3). A card dispute is booked when the network
opens it, as it has taken the money back by then: `receivable_from_merchants` is debited and the processor's clearing account
credited (`CHARGEBACK`, under the network's case reference; D8). If the network rules for the merchant, it gives the amount
back to the processor: the clearing account is debited and `receivable_from_merchants` credited (`CHARGEBACK_REVERSED`, under
the same case, dated by the network's own clock). A dispute the merchant loses books nothing more, so what the merchant owes
stays as it was.

**Customer money is kept apart from the company's own** (a working assumption pending the accountant). Two liability
accounts hold it: `funds_held_for_customers`, what a customer paid in rupees until it is converted or refunded, and
`payable_to_merchants`, what a merchant is owed in the stablecoin until it is sent. They are never revenue. The company's
own money is the revenue accounts (`service_fees`, `spread`, `network_fee_recovery`), the expenses and `owner_funding`.
Customer money reaches revenue only through the named fee lines of a purchase entry, and a test checks that. Before
2026-11-28 one account, `customer_orders`, did both jobs; entries already in a development database keep that name. Gas is paid
in the network's own asset (ETH), which is why a crypto asset records its `NetworkFeeAsset`. If the
exchange fills worse than quoted, the shortfall becomes a debit to `spread`: the gateway absorbs it,
not the customer.

## Compliance

- Screening runs **before** the customer pays (so money is never collected for an order that cannot
  complete) and again **after** payment, bound to the order ID.
- Outcomes: any rejection reason rejects; otherwise any review reason holds the order; only a clean
  result approves.
- Clients see `KYC_REQUIRED`, `KYC_LIMIT_EXCEEDED`, `DAILY_LIMIT_EXCEEDED`, `MONTHLY_LIMIT_EXCEEDED` or
  `COUNTRY_NOT_SUPPORTED`. Sanctions and wallet findings appear only as `ORDER_NOT_PERMITTED`, so a suspect is
  not tipped off.
- After payment, merchants see review, rejection and freezing as one `OnHold` step (reason `ON_HOLD`), and a
  later release as `REFUND_STARTED`; the reviewer API shows the full detail.
- Money from a rejected order is frozen and reported: a reviewer records the report's reference. It can
  only be refunded later through an explicit, reasoned release. There is no path from rejected straight to
  refund, in the code or in the database.
- Reviewers sign in with their own accounts and two-factor authentication (see Reviewer sign-in). The queue lists held orders longest-waiting first and
  flags any waiting longer than `Gateway:Compliance:ReviewSlaHours` (24). Every decision (approve, reject,
  freeze, release) needs a reason and is kept in an append-only log with the reviewer and time.
- Limits per KYC level, in the pivot currency: per payment, per rolling 24 hours and per rolling 30 days
  (placeholders until your policy sets them; docs/decisions.md, question 19). Expired and refunded orders
  do not count. Order creation is serialised per customer, so simultaneous orders cannot slip past a limit.
- Countries: `Gateway:Compliance:CountryMode` is `AllowList` (default, India only) or `BlockList`, and
  `Gateway:Compliance:Countries` (for example `IN,AE`) replaces the default list.

## Idempotency and webhooks

- `POST /v1/orders`, `POST /v1/crypto-payments` and a merchant's refund require `Idempotency-Key`. The same key with the same request
  replays the first response (`Idempotent-Replayed: true`); the same key with another request returns `IDEMPOTENCY_KEY_REUSED`.
  A request is its method, its address and its body: a refund's payment stands only in the address, so with the body alone the
  same amount for another payment would count as a repeat, and nothing would be refunded. A key kept before the address counted (its
  hash is of the body alone) still replays its answer.
- Webhook signatures: HMAC-SHA256 over `timestamp.body`, 5-minute tolerance, constant-time comparison,
  several signatures allowed during secret rotation. Each event ID is processed once; if processing
  fails, the claim is released so the provider's retry is not lost.
- Liquidity, custody and refund calls must be idempotent per order ID: a retried send never sends twice.
  The sandbox enforces this and a test reprocesses completed orders to prove it.
- A payout of rupees is idempotent per payment and attempt number, whichever account it is sent to. After a lost answer the
  next send therefore finds the payout that was taken, and the gateway records the account the network's answer names.

## Payment processor

The gateway collects rupees itself ([own-gateway.md](own-gateway.md)). `Gateway:Fiat:Provider` chooses who:
`Processor` (the default) or `SandboxPartner`, the earlier simulated partner that reports payments by webhook, kept
for its tests. Only the chosen one is the order flow's provider and the source reconciliation checks.

- **Attempts.** Every try by a customer to pay an order is a `PaymentAttempt` with an append-only history. Only legal
  steps happen: Started, then maybe AwaitingAuthentication, then Authorized, Captured and perhaps Refunded; or an
  end as Declined, AuthenticationFailed, Failed or Expired. A finished attempt never changes. An order has at most one
  captured payment: the code checks, and a unique index in PostgreSQL refuses a second.
- **Rails.** One `IPaymentRail` per payment method (cards, UPI, netbanking, bank transfer), each behind the interface a real network adapter will
  implement. A netbanking rail (`INetbankingRail`) also publishes the banks it offers, so the checkout lists exactly those; the
  customer approves at their own bank (`BANK_APPROVAL`), so no bank login ever reaches the gateway. The sandbox rails take test instruments only, refuse any other number even if it passes the checksum,
  and say so without repeating what was typed. The API refuses to start if any rail is not a sandbox rail, if two
  rails serve one method, or if there are none.
- **Bank transfers.** The customer is given an account made for the one attempt and sends the money from their own bank, so nothing
  they type reaches the gateway. A transfer waits `TransferWindowMinutes` (never past the order's deadline), and the sweep, which
  reads the bank's feed first, keeps each credit once (`IBankCreditStore`), matches it to the attempt by the account it was sent to
  and nothing else (`BankCreditMatching.Judge`, in the domain), approves and captures that attempt, and applies the credit; money that
  fits nothing is held in `liabilities:unmatched_bank_credits` and sent back. Each step is saved before the next, so a crash leaves a
  state the next sweep finishes. The payment is dated when the bank received the money (`PaymentAttempt.Capture(..., takenAt)`), so
  money that came in time is not made late by the sweep that noticed it. Matched money is never ended, replaced or given up
  (the processor never lapses a transfer; the database refuses it too: migration 032). The checkout asks the processor what a
  transfer is waiting for, whether its money is being applied, and the latest money for the order that was held or returned
  (indexed by migration 033). In the sandbox, the page's buttons and `POST /v1/sandbox/orders/{id}/bank-transfer` play the
  customer's bank and call `TakeBankCreditsAsync`, which reads the feed as a sweep does.
- **What is never kept.** The processor passes what a customer typed to the rail once. An attempt keeps the brand and
  last four digits (or the UPI address, or the bank's name). The type, the code and the database all refuse text that looks like a card
  number, nothing typed is logged, and a test looks for it in the logs and the records.
- **Steps and crashes.** Each step is saved before the next outside call: the attempt is saved when the network
  approves (before the money is taken), again when captured (before the order is told), and marked once the order
  has it. A crash at any point leaves a state the background sweep finishes. It ends attempts past their time limit,
  captures approved payments (a network's capture is idempotent), records captured payments on their orders (checking
  first whether the order already has the payment), and gives up an approval that cannot be captured for
  `AuthorizationLapseHours`, flagging it for a person (never a bank transfer, whose money has already arrived). A payment
  captured while the exchange is down is still shown to the customer as paid; the order moves on when its own worker retries.
- **Locks.** Starting an attempt, answering the bank's check and capturing hold the order's *payment* lock, a key of
  its own that PostgreSQL shares across instances. Recording a payment takes the order's own lock inside
  `OnRampService`, and refunds are asked for under that lock. The processor never holds both, and the provider's
  refund takes no payment lock, so the two can never wait on each other. A test watches every lock taken and fails on
  any nesting, and another proves the payment lock is held while the network is asked.
- **One live attempt per order.** Starting another ends the one still waiting. While an approved payment is being
  completed no new attempt can start (it could take the money twice), and an order allows at most
  `MaxAttemptsPerOrder` attempts, which slows anyone trying many cards.
- **Books.** The provider publishes the daily settlement report from the processor's own records (payments and
  refunds, by their identifiers), which reconciliation compares with the ledger. A payment the processor took but the
  books do not have yet shows up as a difference until the sweep records it.
- **Risk rules.** Before the network is asked, `PaymentRiskRules` judge the payment from settings under `Gateway:Risk`:
  only the allowed currencies (rupees), a cap on one payment, a limit on what the merchant has taken or has in progress
  over a rolling 24 hours, how often one card or UPI address may be tried (across all merchants, to slow card testing; a bank
  is not counted, as all its customers share its name), and
  how many tries a merchant's customers get in a short window. A merchant on the `Verified` tier (put there by a reviewer, which needs a
  verified business, or named in `VerifiedMerchants` when it is kept in the settings) gets the higher caps; nobody is by
  default. The first rule that fails declines the payment: it is
  saved as a declined attempt with the rule's own code (so a person can see which), the network is never asked, nothing is
  charged, and a waiting attempt of the same order is left alone. A merchant's payments are judged and saved one at a time
  under a merchant lock, taken inside the order's payment lock and let go before the network is asked, so two payments
  cannot both slip under a limit. The limit on tries with one card or address is counted across merchants and is not
  locked, so tries at the same instant can pass it by a try or two. The look-ups use two indexes (migration 016). The figures are conservative placeholders
  for the lawyer and accountant. The checkout page shows each decline in words that do not give a limit away.
- **Merchant refunds** (milestone M3). `MerchantRefundService` judges a merchant's refund under a lock on that merchant's
  refunds (so two refunds cannot both fit under what is left of a payment, or under what the merchant may owe), records it as
  pending with its history, a notification and its own network identifier, and lets the lock go. Only then is the network
  asked, under a lock on that one refund, which the background sweep takes too; the refund is completed and booked in one
  transaction. A failure after the refund is recorded leaves it pending for the sweep, so the merchant's request still
  succeeds and is never repeated into a second refund. In PostgreSQL the refund's insert locks the payment's row and checks
  that the payment's refunds stay within what was taken, so the rule holds even without the application's lock.
- **Card disputes** (milestone M3). A card network's dispute notice names the payment by the reference the network gave when
  it approved it; `CardDisputeService` looks it up among card payments the processor took (an index on method and reference,
  migration 025) and refuses a notice that matches none, and one that matches two is left for a person. It then decides
  under the same per-merchant lock as refunds, so a refund and a dispute of one payment are never judged side by side, and
  records the dispute, its first event, its notification and its journal entry in one transaction. The network has already
  taken the money, so there is nothing to send and nothing pending. In PostgreSQL a new dispute locks the payment's row, as a
  new refund does, and a refund's insert checks for a dispute after taking that lock, so a refund recorded at the same moment
  on another instance either waits and is refused or came first. A notice sent again finds the dispute already recorded and
  returns it.
  A dispute then moves at most twice more, and never back: the merchant answers an `Open` one once, before the deadline
  (`UnderReview`, plain text, never a card number); the merchant accepts it or the deadline passes (`Lost`); or the network
  rules, for the merchant only on an answered dispute (`Won`) and against it whenever the dispute is going (`Lost`). Each move
  is decided under the same per-merchant lock, and saved with its history entry and its notification in one transaction; a
  ruling for the merchant also saves its journal entry (`CHARGEBACK_REVERSED`, which gives the amount back to the processor's
  clearing account and takes it off what the merchant owes), and a loss books nothing. A move another process made first is
  not overwritten: the save checks the dispute's version, and the sweep leaves a dispute that changed meanwhile for its next
  pass. The database holds the same rules (migration 026): a move is allowed only for its cause, an answer or an acceptance only before
  the deadline and a loss for the deadline only at or after it, the answer is kept once, and a dispute that has ended never
  changes.
  The payment worker closes the disputes nobody answered by their deadline as the third of its sweeps, after the payments and
  the merchants' refunds. Each sweep runs inside its own guard: one that fails is logged as an error and tried again on the
  next pass, and the others still run, so a refund the network keeps refusing cannot keep a dispute from being closed on time.
  A pass that is cancelled stops there and is not a failure.
  The alert check for disputes and refunds (`CardPaymentAlertChecks`) reads through the services, not the stores: a dispute
  still waiting for the merchant with `DisputeDeadlineWarnHours` or less to go is a warning, one still open
  `StuckPaymentAfterMinutes` past its deadline is urgent (the worker should have closed it within seconds), and a refund the
  network has not confirmed after `RefundPendingAfterMinutes` is a warning. The reviewer console marks disputes and refunds
  with the same two settings, which the system status gives it, so what the console marks and what the alerts report never
  disagree.
- **Not yet.** The rails themselves do not check currency (the risk rules do), and a payment the processor captured twice at
  a real network would need a refund of the second.

## Hosted checkout

- **Signed links.** A checkout link is the order ID plus an HMAC-SHA256 of it under `Gateway:Checkout:LinkSecret`.
  It cannot be guessed or edited to reach another order, needs no storage, and is checked in constant time. It is
  the customer's only credential: there is no login and no cookie, so there is nothing for cross-site request forgery
  to ride on. An unknown and an altered link get the same "not found" page. A payment made in crypto has its own link
  (`/pay/...`), signed for that purpose alone: a link to a payment never opens an order, and a link to an order never
  opens a payment.
- **Customer view.** `CustomerView` maps every order status to what a paying customer may know: waiting, received,
  refund started, refunded, expired. Compliance states and the merchant's settlement all read as "payment received".
  An unpaid order past its deadline is shown as expired at once, and the page takes no payment for it.
- **Page.** One server-rendered, mobile-first document; every value is HTML-encoded. It loads nothing from other
  sites, and its one style and one script carry a per-response nonce under `default-src 'none'`. Responses are not
  cached, framed (`frame-ancestors 'none'`), sniffed, indexed or sent on as a referrer. It works without JavaScript;
  the script only counts down and reloads when the status changes.
- **Paying in crypto.** A payment in crypto has its own page (`CheckoutPage.RenderCrypto`, built on the same document,
  headers and script as the one above). `CryptoCustomerView` maps its status to what a customer may know: waiting for
  the transfer, waiting for the network (with the confirmations so far), received, expired, refund started, refunded.
  Review, rejection, freezing, settlement and failure all read as "received"; a refund names its cause only when the
  customer's own transfer is the cause (the wrong amount, too late). The page only reads. In the sandbox two forms stand in
  for the customer's wallet and the network (`/pay/{link}/sandbox-pay`, `/sandbox-confirm`); a real custody partner
  replaces them, since the transfer is what moves the payment on.
- **Paying.** The page offers a form for each payment method the processor has a network for (a UPI address, a card, a bank
  to approve the payment at, or a bank transfer), and posts it to the gateway; what a customer types goes to the processor
  once. Every form is answered with a redirect
  back to the page (post, redirect, get), so a refresh or a double click pays once, and the only thing ever added to
  the address is a short code from a fixed list. The page chooses its message by code (`CustomerMessages`), never from
  text in the address bar or a form, so nothing typed can come back. Fields carry no value, the security code is
  masked, and a form over 4 KB is refused before it is read. The bank's check is a code form, "approve in your app" for UPI,
  or "approve the payment at your bank" for netbanking; in the sandbox, buttons stand in for the phone and the bank's page.
  A bank transfer has no such check: the page shows the account made for the payment, with buttons to copy its details, and
  says what became of money that paid nothing. With the earlier partner there is nothing to type, only the sandbox button.
- **Customer messages.** One file holds every sentence a customer can be shown about a payment that did not go through.
  It says "nothing was charged" only where we know it is true: the customer said no, or the bank could not confirm it
  was them. Where the network may have acted without our hearing (it could not be reached, the request timed out, an
  approval was given up) it says "we could not confirm a charge; if you were debited, it will be reversed by your bank".
  A test pins both sets, and a test fails if a decline code is added without a message.
- **Return link.** Per merchant, set by the operator (HTTPS only), never taken from a request, so the page cannot be
  used to redirect customers to arbitrary sites.

## Merchant notifications

Merchants are told about every order status change they may see and every change to their settlement wallets,
through the transactional outbox pattern. Each notification belongs to one aggregate (an order or a wallet):

- **Saved with the change.** When an order step or a merchant's settlement settings are saved, a notification for
  each new merchant-visible event is written to `ops.outbox_message` in the same transaction. If the change is
  rolled back or refused (for example a stale copy), no notification exists; if it commits, the notification does.
  A unique key on (aggregate, event type, event number) stops an event from being queued twice.
- **Merchant view only.** Notifications are built from `MerchantView`: review, rejection and freezing appear
  as one `OnHold` step, and the merchant's events are numbered 1, 2, 3 ... on their own, so gaps in the
  internal numbering cannot reveal hidden steps.
- **Claiming.** A background worker claims due messages with `FOR UPDATE SKIP LOCKED` and a lease (it moves
  `next_attempt_at` forward). Two instances never claim the same message, and a message whose sender died
  comes back once the lease ends. A batch is sent side by side, so that an address that is slow to answer
  does not hold up everyone else's; startup refuses a lease that is not at least 30 seconds longer than
  `SendTimeoutSeconds`, which leaves time to record a message that timed out.
- **Where they go.** To the URL in the settings, for a merchant that is written there. A merchant the gateway
  keeps sets its own, and could name a place that is open to the gateway and to nobody outside, such as its
  database or the address where a cloud machine finds its credentials. So that URL must be https with the name
  of a site, and at each connection the gateway looks the name up itself, connects only to an address on the
  public internet (`PublicAddresses`), and only to the very address it checked. These messages never go through
  a proxy, which would look the name up again. For trying things out on your own machine,
  `Gateway:MerchantSettings:AllowLocalUrls` lifts this; startup refuses it when `Gateway:Checkout:BaseUrl`
  says that the gateway is anywhere else.
- **Order.** Only the earliest undelivered message of each order or wallet can be claimed, so its notifications
  arrive in order. A message that is given up on no longer holds the order back.
- **Retries.** Failures (a non-2xx answer, a redirect, a timeout, a connection error) are retried with
  exponential backoff; after `MaxAttempts` the message is marked as given up with its last error. Delivery is
  at least once; merchants deduplicate on the event ID.
- **Sending again.** A reviewer can return a given-up message to the queue. Only a message that was given up on
  and never delivered can be returned; it keeps its ID and attempt count, so it gets exactly one more attempt. A
  merchant without a webhook URL is recorded as `NO_WEBHOOK_CONFIGURED`, which is not a failure and is not listed.
- **Signing.** Each message is signed when it is sent (not when the batch was claimed), with the merchant's
  own secret, using the same scheme as incoming webhooks.
- **Outbound requests.** The HTTP clients follow no redirects, keep no cookies and do not log URLs, which can
  hold a password in all but name. A URL in the settings must be HTTPS too (HTTP only to localhost).

## Settlement wallets

Each merchant's settlement settings are one unit (`MerchantSettlement`), loaded and saved together with a version
check, and changed under a per-merchant lock on every instance.

- **Screening.** A wallet is screened when it is registered. A clean wallet is approved but can receive payments
  only from `UsableFrom`, the end of a cooling-off period (24 hours by default), so a merchant can disable a wallet
  added without its knowledge, for example with a stolen API key. Any other result, including a screening outage,
  sends the wallet to a reviewer. A blocked (sanctioned) wallet can only be rejected; the database refuses an
  approved blocked wallet too.
- **One wallet per network.** At most one wallet per network is in use, and at most one change per network can be
  waiting. A replacement takes over the moment it becomes usable: the old wallet's `RetiredAt` is set to that
  moment, so there is never a gap or an overlap. If the replacement is withdrawn before it takes over, the old
  wallet simply stays in use; if it is withdrawn after, the network has no wallet until a new one is usable.
- **Evidence.** A wallet's address, network, label and screening never change once stored (a database trigger
  refuses it), a closed wallet stays closed, wallets are never deleted, and every registration, decision and
  withdrawal is kept in an append-only history with who acted and why. Reviewer decisions require a reason.
- **What merchants see.** Neutral statuses only (`CoolingOff`, `UnderReview`, `Active`, `Replaced`,
  `NotAccepted`, `Disabled`); the screening result is for reviewers.
- **Orders.** An order takes its destination from the merchant's active wallet for the quote's network and records
  it on the order; an API request cannot name a destination. The order's compliance screening checks that wallet
  again, before payment and after it, so a wallet flagged since its approval stops receiving payments.

## Reconciliation

- **What is compared.** Each journal entry that records a provider movement carries the provider's own
  record of it: provider, the provider's ID, amount and the provider's time. A provider's settlement report
  lists the same movements. Lines and entries are matched by kind and provider ID.
- **Which day.** Days are calendar days in `Gateway:Reconciliation:TimeZone` (India Standard Time). An entry
  is expected in a day's report if its provider time falls in that day. A report line matches an entry with
  the same ID whatever day the entry falls in, so a movement placed just across midnight by either side still
  matches. The daily run checks yesterday and re-checks the day before, so a movement a provider reports a day
  late clears on the next run.
- **Results.** Each run records its counts and every discrepancy: missing in the books, missing in the report,
  amount or currency mismatch, and duplicates on either side. Runs are append-only evidence; the latest run for a
  day is its current state. Nothing is corrected automatically.
- **Several instances.** A run holds a lock per provider and day, and the daily run skips a day already
  reconciled today, so instances do not repeat each other's work.
- **Sources.** One `ISettlementReportSource` per provider: whoever collects rupees, the custody partner, the
  exchange, the payout network and the bank that receives bank transfers. Each sandbox partner builds its report from
  its own records, independent of the gateway's books. A partner adapter will fetch the partner's report and map its
  transaction types to the entry kinds.
- **The bank's statement** is the one report not compared with the books. It is an `ISettlementRecordsSource`,
  compared with the gateway's own record of each transfer (each credit by the bank's id, each return by its reference,
  each refund of a transfer by the identifier it was asked for with), because the books do not carry the bank's id for
  money that paid a payment. The processor's report ties those records to the books.
- **Not covered yet.** Provider payouts to the company's bank account are not modelled, and the card, UPI and
  netbanking networks publish no statement of their own to check the processor's records against.

## Reviewer console

`GET /review` serves the compliance officer's console: one page, embedded in the API, that holds no data.

- **Same rules as the API.** After sign-in the page calls the reviewer endpoints like any other client, with the
  session token as a bearer token. The `Reviewer` role check, the required reasons, the rule that a sanctioned wallet
  cannot be approved and the append-only review log all apply unchanged; the page adds no authority of its own.
- **The session token.** Held in a JavaScript variable only: never in browser storage, a cookie or an address. With
  no cookie there is nothing for cross-site request forgery to ride on, and reloading or closing the page forgets the
  token. Signing out, or 30 minutes without activity, also ends the session on the server.
- **Lockdown.** The checkout page's headers (`default-src 'none'`, a per-response nonce for the one style and the
  one script, `connect-src 'self'`, `frame-ancestors 'none'`, no caching, no referrer, no indexing), plus
  `form-action 'none'`: no form ever submits by itself, so a typed password can never end up in an address bar or
  a server log. Everything from the API is written into the page as text, never as HTML, so a merchant name, label
  or error message cannot add markup or script.
- **What it shows.** Held and frozen payments, wallets under review, money that arrived by bank transfer and is not
  finished with (and what was sent back last, both read only), the latest reconciliation run per provider and
  day with its differences, notifications given up on in the last 7 days (listed newest first from a partial index
  on `dead_at`), every merchant with what may be done to it, the people with a wallet whose papers wait, and whoever of
  them is looked for by address (sent in the body of a request, never in an address of the page or the API), the money on its
  way between their cards and wallets (read only), whether the ledger balances, and `GET /v1/review/system`: backups, open
  problems and alert emails (see Alerts).
  `Gateway:Review:ConsoleEnabled=false` turns the page off; the API is unaffected.
- **Shared with the merchants' page.** This page and `GET /merchant` are each put together from their own file and one
  common style sheet and script (`Pages/Common.css`, `Pages/Common.js`), which hold the session, the requests and how
  things are shown. `EmbeddedPage` does that and sets the headers, so the rules above hold for both.
- **Layout.** Cards, and tables that keep words whole and scroll sideways inside their card on a narrow screen, so
  the page itself never scrolls sideways. A tile is highlighted when its count is above zero, when it shows a bad
  state, or when its renderer says so explicitly (the backup tile shows an age as text, not a count).

## Merchants

A merchant is kept in one of two places: the gateway's settings (`Gateway:ApiKeys:Clients`, read when it starts), or the gateway's
own storage, where a reviewer opens and changes its account while the gateway runs.

- **One place to ask.** Whatever needs to know something about a merchant (its name, limits, terms, return address, or whether it may
  take payments) asks `MerchantDirectory`, which answers for both kinds. Nothing about an account is cached, so a change by staff
  counts from the next question on, on every instance. A merchant in the settings always counts as active.
- **The account.** `Merchant` (in the domain, with no I/O) holds how the merchant is set up, its API keys and its history, and is
  loaded and saved as a unit with a version check. `MerchantRegistry` makes one change to a merchant at a time, under a per-merchant
  lock. An account starts onboarding, on the standard limits. It is activated once, and can then be suspended and resumed. Setting
  something to what it already is records nothing.
- **What a status stops.** An account that is not active is refused where new business starts: a quote, an order, a payment in crypto,
  and a customer's try to pay an order made earlier (`RequireActiveAsync`, before the risk rules, so a refused try counts against
  no card). A suspended one is also refused a new wallet, payout account or API key (`RequireNotSuspendedAsync`). Everything else goes
  on: what was taken is settled, and the merchant can still read, refund and withdraw.
- **API keys.** A key is `gwk_test_` and 256 random bits, shown once, to the merchant that made it. The gateway keeps its SHA-256, its
  last four characters, a label, who made it and when it was last used (to the minute). Only text with a key's exact form is looked up.
  A merchant has at most five keys in use; a revoked one stays on record and stops working with the next request. Staff can revoke a
  key; they cannot make or see one.
- **What a merchant sets itself.** Its keys, where its notifications go and where its customers return to (`MerchantOwnSettings`),
  signed in on its page and never with an API key: the principal of a merchant's session has a role of its own, which the payment
  endpoints do not accept, and an API key's role is not accepted here. Staff can take each of these away, with a reason, and set none.
  An address is kept in plain ASCII, so that a name that only looks like another one is seen for what it is (`MerchantUrls`).
  Reviewers, the merchant's history and the logs show only the site of a webhook.
- **Secrets that must be read back.** A merchant's authenticator key and its webhook secret are encrypted before they are stored
  (`SecretProtector`: AES-256-GCM with a random nonce, `v1.<key ID>.<text>`), with a key that is only in the settings
  (`Gateway:Secrets:Key`), so whoever reads the database or a backup cannot use them. What a secret is for and whose it is are part of
  the encryption: one merchant's secret copied to another's record, or a webhook secret to where an authenticator key belongs, does not
  open. At start-up `SecretRenewal` encrypts what is still under an earlier key (`PreviousKeys`) again and logs what it cannot read,
  which stops nothing else. In memory, a gateway without a key makes one for as long as it runs; with PostgreSQL it refuses to make a
  link or a webhook until one is set. The PINs of people with a wallet are kept under the same key.
- **IDs.** One table (`gateway.api_client`) holds the ID of every merchant there ever was, with who keeps it (`source`, which never
  changes). An ID is never given twice, nor to a reviewer's username or a name the gateway uses for itself, so a name in the books, a
  history or a log means one party. The API does not start when its settings name a merchant it already keeps, or a reviewer who has
  a merchant's ID.

## People's wallets

What a person keeps in the app and spends in shops ([wallet.md](wallet.md) has the rules, the settings and what comes next). It is a part of
its own beside the merchants' gateway and shares the ledger, the clock and the way errors and repeated requests are answered.

- **One owner of the rules.** `WalletBalance` (in the domain, with no I/O) changes a balance only by a `WalletMovement`. Three services ask it to: `TopUpService` when a card
  has paid, `WalletService` when a shop is paid, and `SendBackService` when what is left goes back. Money goes in and out of a wallet nowhere else.
- **Saved together or not at all.** A movement, the balance it leaves and its journal entry are one transaction, made over the balance that was
  read (a version check) and once for a request (`Idempotency-Key`). Whoever comes second looks again.
- **Checked against the ledger.** `liabilities:wallet_balances` is what people are owed. The database lets nothing but a movement touch it and
  refuses a movement whose entry says something else; `CheckBooksAsync` still compares every wallet with the ledger, for the reviewers' console.
- **Money from a card is a payment of its own** (`TopUp`, `TopUpService`), not one of a merchant's orders: it has no merchant, no crypto and no settlement. It uses the same
  card network port (`IPaymentRail`) and the same fresh prices. Each step is saved before the network is asked for the next one, and the network is asked with the top-up's own
  ID as the key, so a step can be repeated after a crash: `SweepAsync`, in the payment worker, finishes whatever is halfway. One thing at a time happens with cards in a wallet
  (`OrderLockKeys.WalletCards`), and the movement that puts the money in is saved with the top-up and both journal entries in one transaction. A phone that loses its connection
  does not stop what its owner agreed to. The sweep asks its store for money and for cards that nobody answered about apart, and takes the money first: however many people walk away
  from their bank's question, they keep nobody's money waiting.
- **Money goes back to the card it came from** (`SendBack`, `SendBackService`), and nowhere else. An offer has one part for each payment by card, and is agreed to as a whole: all
  parts leave the wallet in one transaction, each with a movement and an entry of its own, and only then is the network asked for each. So money that is on its way back can no
  longer be spent, and one card that is slow does not hold up another. What a card can still get is worked out from the top-ups and what has gone back
  (`ISendBackStore.ListChargesAsync`), and the database adds it up again at the moment somebody agrees.
- **A person is kept apart from their wallet.** `WalletHolder` is who signed up, their papers, the freezes and the history; `WalletBalance` and the
  movements know only the wallet's ID. What is known about a person has to go one day, and the books have to stay, so there is no name, address or
  number in either the movements or the history. A person's changes run one at a time (`WalletPeople`, under the wallet's lock) and are saved over the version that was read.
- **One question before money moves.** `WalletStanding.WhyMoneyStands` answers it from the visa staff approved and the two freezes, on every movement and
  against the clock at that moment. The database asks it again when the movement is saved, and locks the person's row while it does, so a freeze that comes at the
  same moment is either seen or waits its turn.
- **Signing in** is the same code as the reviewers' (`AccessService`: the pause, the sessions, the log), over tables of its own. What differs: the name
  is an e-mail address, and the second factor is a code that is mailed (`WalletCodes`), because a visitor has no authenticator app and no phone number that
  works in both countries. A code belongs to a ticket that only the asking app holds. The gateway keeps the SHA-256 of the ticket, and of the ticket with the code, so
  whoever reads the database cannot try the million codes there are. Anybody on the internet can come here, so hashing passwords takes turns (`PublicPasswordChecks`) and a
  stranger learns nowhere whether an address has a wallet. A freeze raises a number that every session was opened with, which ends them all at once.
- **A PIN, and phones that are remembered** (`WalletPins`, `WalletPin`). Whoever enters a PIN gets five tries in a row; each is counted under the wallet's lock and saved
  before the answer, and nothing cancels it, so neither many tries at once nor hanging up in time gets more of them. A slow hash does not protect six digits, so what is kept
  is the hash encrypted with the key for secrets. A phone that is remembered has a secret of 256 random bits, of which the gateway keeps the SHA-256. The two together open a
  session like any other: one is what the person has, the other what they know. Every freeze forgets all phones.
- **A session of its own.** The app's token gives the role `WalletHolder` and one wallet. No other endpoint accepts that role, and
  the wallet's endpoints accept no other.
- **The numbers of a passport and a visa** are a type of their own (`PapersNumber`) whose text is the mask, so a log line or a message cannot have a whole one
  in it. They go to `IPersonVerifier` and are not kept. The database takes only the masked form.
- **One app, and it only shows and asks** ([app/README.md](../app/README.md)). It is made with Flutter, from one code for Linux and browsers now and
  for phones later. It has no rule about money that counts: it says early what the gateway would refuse, and the gateway still decides. What is on its way between a
  card and the wallet is a part of the gateway's answer about the wallet (`cardMoney`), so the app has nothing to remember, and shows it after it was closed as well.
- **Browsers get the app from the gateway** (`WalletApp`, at `/wallet/`), so the app and what it asks for have one address, and no other
  site needs leave to use the wallet's API. The API gives out the files of one folder by a list of the kinds of file the app is made of,
  with a content security policy of their own: the app draws itself with WebAssembly, or with JavaScript in an older browser. The files keep
  their names from one version to the next, so a browser asks each time whether they are still the same. The proxy compresses them, and
  nothing else.

## Reviewer sign-in

Each reviewer is a person with their own account; there are no reviewer API keys (an API client with the `Reviewer`
role stops startup). Accounts are settings under `Gateway:Review:Reviewers`, made by the setup command
(`src/FiatCryptoGateway.ReviewerSetup`) on the reviewer's own computer.

- **Two factors.** A password, stored only as PBKDF2-HMAC-SHA256 with a random salt and 600,000 iterations (startup
  refuses weaker hashes), and a time-based code (RFC 6238: HMAC-SHA1, 6 digits, 30 seconds) from an authenticator app
  holding a 160-bit key. Codes from one step either side of now are accepted for clock drift, but each step works
  once: the last step used is stored, and using it is an atomic database update, so the same code cannot open two
  sessions even on two instances at the same moment.
- **Failures.** Every failure answers the same `SIGN_IN_FAILED`: unknown username, wrong password or code, a reused
  code or a paused sign-in. An unknown username is checked against a decoy hash, so it takes as long as a real one,
  and what was typed as a username is never logged (it may be a password). Five failures in a row pause sign-in for
  15 minutes; attempts during the pause are logged but do not lengthen it. Before any password is checked, each
  network address may make 10 sign-in requests a minute, which also stops password hashing being used to load the
  server.
- **Sessions.** A session token is `rvs_` and 256 random bits; only its SHA-256 is stored. Requests with a session
  token are authenticated by the session handler, everything else by the API-key handler, and the token is checked
  against the store on every request. A session ends on sign-out, after 30 minutes without use, after 12 hours, or
  when the reviewer's settings are removed or their password hash or authenticator key changes (the session records a
  fingerprint of both). Reviewer principals carry only the `Reviewer` role, so they cannot use merchant endpoints.
- **Evidence.** Sign-ins, failures, pauses, refused attempts and sign-outs go to an append-only log; sessions are
  kept, and the database lets a session only be used and then ended once. A reviewer's decisions are recorded under
  their username. After sign-in the console shows the previous sign-in and how many attempts failed since, so a
  reviewer notices someone else trying.

## Merchants' sign-in

Merchants sign in at `GET /merchant` and `/v1/account/sign-in`. What makes a sign-in work is the same code as the reviewers'
(`AccessService`: the two factors, the pause, the sessions, the log), over tables of its own (`ops.merchant_guard`, `merchant_session`,
`merchant_access_event`). What differs:

- **The account comes from the merchant's record,** not from the settings. Staff make a link (`MerchantAccessService.InviteAsync`); the
  merchant opens it, is given a new authenticator key each time, and sends back a password with a code for that key. Only then is the
  sign-in set and the link closed, in one save with a version check, so a link opens one sign-in however often it is tried at once.
- **The link** is `/merchant#invitation=mci_...` with 256 random bits. What comes after the `#` is not sent to a server when the page is
  opened, so it is in no log; the page posts it. Only its SHA-256 is stored. A merchant has one open link at most.
- **A wrong password leads to no pause.** A merchant's ID is no secret, and a pause would let anyone keep the merchant out. Guessing is
  slowed by the limit for each network address and by the length of a password (at least 12 characters). Wrong passwords are counted,
  not logged one by one, because anyone could fill a log that is kept for ever; the merchant is told the count when it signs in. A
  wrong code after the right password counts, is logged, and pauses sign-in as for a reviewer.
- **Turns.** The page is open to the internet, and checking a password is slow on purpose. Half the processors at most check
  passwords for it at one time and 16 more requests wait; any more get 503 with `Retry-After`, so a flood of them leaves the rest of the
  gateway running.
- **Sessions** are `mcs_` tokens, stored and ended by the same rules. Setting a new sign-in, or staff removing it, ends them with the
  next request, because a session keeps a fingerprint of the password hash and the authenticator key it was opened with. A suspended
  merchant can sign in.

## The merchant's dashboard

Everything after sign-in on `GET /merchant` reads and acts through `/v1/account/...` (`MerchantDashboardEndpoints`).

- **One set of rules.** The balance, the statement, refunds, disputes, wallets and payout accounts are served by the same handlers as the
  merchant's API key uses, under a second address with another kind of credential. Neither can do or see what the other could not, and
  the limits on refunds hold across both. Quotes, orders and payments in crypto are made with a key only.
- **The list of payments** (`MerchantPaymentService`, `IMerchantPaymentList`) puts orders and payments in crypto together. A part starts after
  the last row shown (its time, then its ID), so that nothing is shown twice or left out while new payments arrive. PostgreSQL takes at most
  one page from each of the two tables by their merchant index and merges them; refunds and disputes are read for the rows shown only. The
  search is for whole IDs only.
- **What can still be refunded** (`MerchantRefundService.GetAllowanceAsync`) is worked out by the rules that judge a refund
  (`MerchantRefundRules`), so the page never offers an amount that would be refused. The refund itself is judged again under the lock.
- **On the page** the state of one signed-in merchant is in one object, which is replaced when the session ends, and whatever shows data is an
  element that was empty when the page arrived, which is emptied again. An answer that comes after a newer question is thrown away.
- **A refund that got no clear answer** keeps its `Idempotency-Key`, so that sending the same again cannot refund twice. The page says when a
  refund it is told about had been made before.
- **Where the page is** stands after the `#` of its address, so Back and Forward work without a reload, which would sign the merchant out.
  What a merchant searches for never goes there, and the proxy hides it in its logs, because a customer's ID can be personal.

## Business checks

`BusinessVerification` takes the number a merchant sends (`POST /v1/account/business`), asks the verification company (`IBusinessVerifier`)
and keeps what comes of it on the merchant.

- **Who decides.** The registered name is compared with the merchant's by the same rule as the holder of a payout account (`NameMatcher`).
  Matched and with nothing found, the business is approved in the same save; anything else is `UnderReview` until a reviewer decides. One
  on a sanctions list can only be rejected. A decision names the check it is about, so a reviewer never decides about a business sent
  after the page was loaded.
- **Asking comes first, then the lock.** The company is asked before the merchant is locked, so that a slow answer holds nobody up. The
  rules (none waiting, none verified, 10 tries in 24 hours) are checked before asking, so that it is not asked for nothing, and again when
  the answer is saved. No answer means that nothing is kept, and a 503. Each copy of the gateway asks about one number at a time for each
  merchant (`OneAtATime`): numbers sent all at the same moment would otherwise all be asked about before the first counts as a try. A
  second one gets the same 503. The passports and visas of people with wallets are asked about in the same way.
- **The gate.** `Merchant.Activate`, `Resume` and a higher tier need an approved business; an approval can be taken back only when the
  merchant is not active and on the standard tier. The database has both rules (migrations 037 and 038). Taking an approval back reads the
  merchant's row under a shared lock, and a change of the merchant locks that row, so of two such changes at once the later one waits,
  sees what the first did and is refused.
- **What goes where.** The whole number goes to the company and nowhere else: not to the database, the logs or an answer (`BusinessNumber`
  writes itself masked). The findings, the registered name and the reasons are for reviewers. The merchant gets `BusinessCheckView`.
- **Alert.** `BusinessCheckAlertChecks` warns when a business has waited `ReviewWarnAfterHours`, naming only the merchant.

## Persistence

Storage is chosen with `Gateway:Storage:Provider`: `InMemory` (default; lost on restart, one instance only)
or `Postgres` (connection string from `ConnectionStrings:Gateway`).

- **One transaction per step.** Each change to an order is saved with its new history rows and the
  journal entries it caused, so a crash can never leave a ledger entry without the state change (or the
  reverse). Retrying a step is safe because providers are idempotent per order.
- **Several API instances.** A per-order PostgreSQL advisory lock is held for the whole step, including the
  provider call, so two instances never call a provider for the same order at once. The save itself locks
  the row (`SELECT … FOR UPDATE`) and checks the version the order was loaded at; a stale copy is refused.
  A test runs two instances against one database and checks that crypto is bought and sent only once.
- **Migrations.** The SQL files in `db/migrations` are embedded in the persistence project. The API applies
  pending ones at startup (instances take turns), or `db/migrate.sh` applies them; both record versions in
  `ops.schema_migration`.
- **Times to the microsecond.** The gateway's clock (`MicrosecondTimeProvider`) reads the time to the whole microsecond, the
  precision PostgreSQL keeps; the system clock ticks in tenths of one. A time handed out when a record is written (in the
  answer, in its webhook, or in an answer replayed for a repeated `Idempotency-Key`) is therefore the time read back later,
  and the in-memory storage keeps the same times as PostgreSQL. Timers and timestamps for measuring are the system clock's.
  Tests may register their own clock before the gateway's services.

The schema enforces in the database what the domain enforces in code:

- journal entries balance per asset (checked at commit) and have at least two lines;
- an entry that records a provider movement names it completely (provider, the provider's ID, amount, time),
  and the same movement can be booked only once per kind of entry;
- ledger and order history are append-only (no update, delete or truncate);
- order events follow allowed transitions and continue from the previous event;
- a quote backs one order, a provider payment settles one order, quote figures add up.
- a payment made in crypto (migration 017) has its own tables: the payment with its quote, its events, its compliance
  decisions and its reviewer actions. They follow the same rules as an order's: events follow the allowed transitions (the
  table is compared with the code by a test) and continue from the previous event, history cannot be changed, the figures
  add up (what the customer sent is the fee, the GST, the network fee and the merchant's amount), a deposit address belongs
  to one payment, and a transaction can pay only one payment;
- the states a payment in crypto passes through when the merchant is paid in rupees (sold, payout sent, payout failed) are in
  the same state machine (migration 018), compared with the code by the same test. Such a payment's figures, its sale and every
  payout sent for it are stored with it (migration 020): the figures add up to the price, and neither they nor the sale can change;
- a merchant's payout destinations (migration 019) are kept like its settlement wallets: their history is append-only, only a
  destination's status and retirement can change, a closed one stays closed, an approved one can only be disabled, one whose
  holder is blocked can never be approved, and a reviewer's decision always has a reason. The masked form the gateway shows
  cannot hold more than four digits in a row, so a whole account number cannot be stored by mistake (the payout partner holds the
  details);
- a merchant's account (migration 034) starts onboarding on the standard limits, moves one status at a time and one version at a
  time, and is never deleted; its history is append-only, and every entry in it has a reason but those about what a merchant did
  itself; an API key can only be used and then revoked once, its last use never moves back, and a revoked key never changes again;
- a merchant's sign-in (migration 035) and its webhook (migration 036) are each one row in force at most. A change ends that row and
  begins another; the ended row stays without its secrets. The columns take only a password's hash and an encrypted text, so neither
  a password nor a secret can be stored as it is. A link can only be closed, once, and a session only be used and then ended once;
- a business a merchant sent (migration 037) keeps what was sent and found as it was: only its status moves, forward, and one on a sanctions
  list can never be approved. A merchant has one that waits or is approved at most. The number has a masked form only. A merchant becomes
  active, or gets a higher tier, only with an approved one (migration 038), and none can be taken back while it is or has;
- a person's wallet (migration 040): a balance starts empty, never goes below nothing, and when a transaction ends is what its last movement
  left; movements continue one from another without a gap, are made once for a request and never change; each is in the ledger with
  exactly its amount, and nothing else touches what is owed to people;
- whoever signed up for a wallet (migrations 041 to 043, and 047): a wallet comes with its person in the same transaction, and stays theirs. Of a password, a code, a
  ticket, a session token and a phone's secret only hashes fit in the columns, of a PIN only something encrypted, and of a passport and a visa only the masked form. A code
  works once and a session ends once. A PIN that is blocked never works again, and no phone is remembered without one that works or after everybody was signed out.
  Papers move forward only, and ones with a lost passport or somebody on a sanctions list in them can never be approved. The same person has one approved wallet.
  Money moves only while the papers are approved, the visa runs in India's time, and nobody froze the wallet. The history is append-only;
- money between a card and a wallet (migrations 044 to 046): the card pays, and gets back, exactly what the rate that was shown makes of it. What was agreed to never
  changes, and its state only moves forward. Nothing but a card puts money into a wallet, and only once for each time it pays; no card gets back more than it paid. A wallet has
  one card under way at a time. The books say about each exactly what happened to it, and what is neither in the wallet nor on the card is owed to its owner;
- a journal entry belongs to an order, a crypto payment, a bank credit, a movement of a wallet, or money that a card adds to one or gets back: the foreign key
  to orders was replaced by a check at commit that the entry's subject exists in one of these tables, so an entry for none is refused (and its payment's change with it).


## Alerts

- **What is checked.** `AlertChecks` asks the review queue, the wallet review list, the processor's own attempts, the
  latest reconciliation run per provider and day, the notifications given up on in the last day, and (when
  `BackupMaxAgeHours` is set) the backup container's runs in `ops.backup_run`. Each problem has a key that stays the
  same while it lasts and changes when it gets worse (a held payment's `due` becomes `overdue`).
- **Stuck payments.** Three kinds, all urgent, named by short order ID and merchant: an approval not captured, a
  captured payment its order has not recorded (each after `StuckPaymentAfterMinutes`), and an approval given up after
  `AuthorizationLapseHours` (for `LapsedApprovalReportDays` after it was given up; the customer may be debited, so a
  person checks the network's own report). The processor's sweep keeps trying meanwhile, so these appear only when it
  cannot finish. The lapsed look-up has its own partial index (migration 014). An approved bank transfer that is not captured is left
  to `BankTransferAlertChecks`, which reports its money: that money stays matched until the payment is taken, so it is always found
  there, and one stuck payment is one problem.
- **Merchants that owe.** `MerchantDebtAlertChecks` (through `MerchantAccountService`, not the stores) warns for a merchant that has
  owed the gateway money for `MerchantOwesAfterDays` (7) while none of its payments is waiting to be paid out, longest first. A
  merchant paid as soon as it sells always owes something for a moment before its next settlement takes it, so only a debt that
  stays is reported. The text names the merchant and the whole days, never an amount.
- **Orders whose merchant has not been paid.** `OrderPayoutAlertChecks` (on `IOrderStore`) lists the orders waiting with their crypto
  bought (`CryptoPurchased`), reads each again, since the sweep may have sent it since the list was made, and reports one urgently
  once its merchant fell due `StuckPaymentAfterMinutes` ago or more. The wait is counted from the order's `SettlementDueAt` (its
  last event, the purchase, for an order with none), so the days a payout schedule makes a payment wait are not a stuck payment. At most 200 are named, the
  longest wait first, by short order ID and merchant. It reads every waiting order on each pass, which wants a "due by" filter at
  volume, as the sweep does; an order whose crypto has not been bought has no check of its own. `AlertText.Length` words a length
  of time for this check and for the card payments' checks.
- **Bank transfer money.** `BankTransferAlertChecks` (on `IBankCreditStore`) looks at up to 200 credits the gateway has not finished
  with, what arrived first first, and reports one that has waited past its step's time (`BankCreditWaits`, counted from when the
  gateway recorded it): urgently while it is not yet matched or held, or pays a payment not yet completed, for
  `StuckPaymentAfterMinutes`; as a warning while it waits to go back for `RefundPendingAfterMinutes`. The text names the merchant
  and short IDs only, never the sender or the amount.
- **People's papers.** `WalletPapersAlertChecks` reports the passport and visa of somebody with a wallet when the verification company found something and staff have
  not decided for 18 hours. Papers with nothing found wait until the person comes, however long that takes, and are not reported. The text has the wallet's short ID and the
  time, never who it is or what was found.
- **Card money of people's wallets.** `CardMoneyAlertChecks` (on `ITopUpStore` and `ISendBackStore`) looks at up to 200 of each kind that are on their way, whatever has waited
  longest first. It reports urgently money that a bank agreed to and that could not be taken, or that was taken and is not in the wallet, for `StuckPaymentAfterMinutes`; and as a
  warning money that waits to go back to a card for `RefundPendingAfterMinutes`. `CardMoneyWaits` says what is too long, for the check and for the reviewers' list, so the email and the
  page never disagree. The text has the wallet's short ID and the time, never who it is, the card or the amount.
- **When to email.** `AlertService` compares the problems with the last email in `ops.alert_log`: new keys mean an
  email; open problems are emailed again after `RemindAfterHours`; an empty list after problems means one "all
  clear". A failed send records nothing, so the next check tries again. The check holds a lock (the order lock, on an
  ID no order has), so instances never send the same email twice.
- **What the console shows.** `SystemStatusService` answers the reviewer endpoint with: the backup state, derived
  from the latest attempt and whether the check reports no recent success (`Failed` outranks `Stale`, since it says
  why; `NotSetUp` when there is no backup container and none is watched); the problems the alert check finds right
  now, urgent first, run live so they show even while emails are off; and the last ten emails, each with its problems
  summarised by kind from the logged keys (for example "2 held payments, 1 failed notification"). Ages are measured
  against the server's clock, which the response carries.
- **What an email says.** Short order IDs, merchant IDs, counts and waiting times; no customer IDs, names, amounts or
  screening details, since email is less protected than the console. Plain text, through any SMTP server (MailKit),
  with STARTTLS or TLS; unencrypted SMTP only to a server on the same machine.

## Deployment

The container setup (`Dockerfile`, `docker-compose.yml`, `deploy/`) puts the API behind an HTTPS proxy:

- **Image.** Built from source with the .NET SDK and run on Microsoft's chiseled ASP.NET Core runtime with time zone
  and culture data (`-chiseled-extra`): no shell or package manager, a non-root user. Image versions are pinned and
  should be raised regularly for security fixes. The container's file system is read-only and it holds no Linux
  capabilities. Its health check runs the API's own `--health-check` mode, which asks `/health` on the local port.
- **Proxy.** Caddy terminates TLS with certificates it obtains and renews itself (a local authority for localhost,
  Let's Encrypt for a domain), redirects HTTP to HTTPS, sets HSTS, removes its `Server` header, caps request bodies
  at 1 MB, and answers the reviewer console and review API only from `GATEWAY_REVIEW_FROM` (private networks by
  default); the merchants' page answers from anywhere. Its logs hold no payment links, which are customers' credentials:
  they stand as `/checkout/[hidden]` and `/pay/[hidden]`, and anything else in an address that looks like one is hidden too.
  The headers of answers are left out, because after a payment one of them is the link of the page to go back to, and so is
  the page a browser says it came from. What a merchant searches its payments for can name a customer and stands as
  `find=[hidden]`. All of it holds for the access log and for the log of errors, which names the request whenever the API
  cannot be reached; the container checks read both, with made-up links and with those of orders just paid. Authorisation
  headers are never logged. Responses are not compressed, so no secret shares a compressed response with attacker-chosen text.
- **Client addresses.** Behind the proxy every connection comes from the proxy. The proxy overwrites any
  `X-Forwarded-For` a client sends with the address it saw, and the API reads that header only from addresses in
  `Gateway:Proxy:TrustedNetworks` (the proxy's fixed address in Compose), using only the last entry. With no trusted
  networks configured the API ignores the header entirely; ASP.NET Core would otherwise trust every sender when its
  lists are empty. The sign-in limit therefore counts each real client separately, and no client can pose as another.
- **Networks.** The proxy and API share one network, which can reach the internet (for merchant webhooks). The API
  and database share another with no outside access. The API is not published on the host; the database is, on
  127.0.0.1 only, for local tools.
- **Backups.** A separate container (PostgreSQL's client tools at the server's version, age, rclone) dumps the
  database nightly and at start. The unencrypted dump exists only in memory (`/tmp` is a tmpfs). It is restored into a
  scratch database and checked before anything is kept: `verify.sql` (balanced ledger, whole journal entries, schema
  version, append-only triggers present), and, for every table whose rows may not be deleted, a row count between the counts
  taken just before and just after the dump. The database itself says which tables those are, so a new one is never left out,
  and the copy must protect the same ones. Only then is it encrypted to the age recipients and saved with a SHA-256
  manifest. `gateway-restore` checks the manifest, decrypts, restores into a new database (it refuses the live one
  and any existing one), and runs the same checks. The container is unhealthy after a failed run or 26 hours without
  a success. Backups are point-in-time snapshots; continuous WAL archiving belongs with the managed database.
- **Checks.** On every push CI builds the images, starts the whole stack with throwaway settings and uses it from outside.
  `onboarding-test.py` makes a reviewer with the setup command and takes on a merchant through the proxy, up to its first payment,
  while the API keeps running, and then looks for every password, key, link and session of it in the containers' logs.
  `wallet-test.py` signs a made-up person up for a wallet, has staff approve their papers, adds money with a test card, pays a test shop and sends back what is left, and
  looks for their address, password, passport number, card, ticket and session in the logs in the same way.
  `smoke-test.sh` checks the proxy: certificates, headers, who may reach what, and what it logs. `test-backup.sh` pays with every
  method, backs up, restores and compares, and starts a second gateway on the restored copy with the same settings, where that
  merchant must be able to sign in, see its payment and use its key, and that person to sign in and find their money. All that a recovery needs beside the backup is
  `Gateway:Secrets:Key`: with another one the merchant cannot sign in.

## Deliberately not built yet

- For people's wallets: paying by a shop's code, a way back in without the password, erasing what is known about a person, and everything else in
  [wallet.md](wallet.md#what-comes-next).
- Any real provider adapter, real KYC, real prices.
- Keeping who made a refund, answered a dispute or changed a wallet: a person on the merchant's page or its server. The merchant's account
  keeps who made and revoked its keys and changed its webhook and return address; payments, disputes and wallets do not.
- Paying a merchant what it won back in a dispute after the amount had been taken out of a payout. It counts against what it owes next.
- Sending a payment made earlier somewhere else when its wallet is withdrawn.
- A merchant refunding a payment made in crypto.
- Checking a merchant's business again after some time, and a verification company that answers later instead of at once.
- More than one sign-in for a merchant, with roles; recovery codes; a merchant changing its own password or authenticator without a
  link from staff.
- Closing a merchant's account for good. It can only be suspended.
- An admin UI for reviewer accounts (configured through settings for now): reviewers changing their own password or authenticator,
  recovery codes, and a reviewer's role limits (for example who may release frozen money).
- Travel Rule data exchange.
- Settling an order paid in rupees to the merchant's bank account: an order pays stablecoins to the merchant's wallet, and only
  a payment made in a stablecoin can be paid out in rupees (M9).
- Returning to the customer rupees that cannot be delivered to the merchant (A11 in
  [compliance-backlog.md](compliance-backlog.md)).
- Proof that a merchant controls a registered wallet (for example by signing a message), if the partner or the law requires it.
- Reconciling provider payouts to the company's bank account.
