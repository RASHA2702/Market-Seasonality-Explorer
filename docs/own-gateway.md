# Our own payment gateway

**Status, 2026-11-28:** milestone 1 is accepted, and the five assumptions at the end of this file are **confirmed**. The
legal, crypto-settlement and accounting positions under "Working assumptions" are **WORKING ASSUMPTIONS**: defaults to
design and build against, **pending written advice from an Indian fintech lawyer and a chartered accountant**. They are
**not legal or tax advice**. The rules and figures in them are as you gave them; I have not checked them against the rules
themselves, and nothing in them is final until the lawyer and the accountant confirm it in writing.

**Direction decided 2026-11-27:** "we should be independent of [the payment partner] and create our very own payment
gateway. For now scale it as a sample project; we can scale it as a startup once we can complete the project."
The plan below applies until you change it. It replaces the partner-first plan for collecting rupees (questions 3 and 11
in [decisions.md](decisions.md)); [partner-integration.md](partner-integration.md) is kept for later. What stands between
the sample and real money is listed, with owners, in [compliance-backlog.md](compliance-backlog.md).

## What it means

- **A sample project first.** The gateway stays **sandbox only**: no real money, no real card numbers, no live
  credentials. That rule from your brief does not change, and since 2026-11-28 it is a **hard rule**: no real card, UPI or
  bank money is accepted until either (a) we hold RBI payment aggregator authorisation, or (b) a licensed payment
  aggregator or bank is the merchant of record and holds the money. The startup guards that refuse any mode but Sandbox,
  live credentials and any payment network that is not a simulated one all stay. No sandbox-only safeguard is removed.
- **The software is entirely ours.** Checkout, payment methods, customer authentication, risk checks, authorising and
  capturing payments, refunds, disputes, merchant balances and settlement, reconciliation and the admin console are
  built and tested here, with our own rules and our own ledger. Nothing in the design waits for an outside company.
- **One thing software cannot do alone.** Reaching real money networks (UPI, card networks, banks) needs an agreement
  with a bank or licensed provider and the right authorisations, whoever writes the code. So each network is a *rail*:
  one small interface, with a simulated sandbox rail now. Going live later means writing one real adapter per rail and
  getting the licences (see "Beyond the sample" below), not rebuilding the gateway. The preferred route is a real bank's or
  licensed payment aggregator's adapter behind that interface, so the licensed partner holds the customer's money (see
  the legal position under "Working assumptions").

## What we keep and what changes

| Keep (already built and tested) | Change |
|---|---|
| Quotes, orders and the order state machine; the double-entry ledger | The "payment provider" stops being a simulation of a third party. Our own **processor** takes its place (`IFiatPaymentProvider`), with its own records. |
| Compliance checks, held payments, reviewer console and sign-in, alerts, backups | The hosted checkout collects the customer's payment details and authenticates the payment, instead of a Pay button that stamps a signed event. |
| Merchant settlement wallets, webhooks to merchants, reconciliation | A captured payment is recorded on the order directly, in-process. The signed webhook endpoint stays for any external provider added later. |
| The crypto side (simulated liquidity and custody, wallet screening) | The processor publishes its own daily settlement report, built from its records, for the existing reconciliation. |

The crypto side (questions 8, 14, 15 and 17) is unchanged for now: simulated, and still never held by the company. It
is the next place a licensed partner may be needed in a startup.

## Shape

```
Customer ─► hosted checkout (card | UPI | netbanking | bank transfer)
              │
              ▼
        Processor  ── instrument capture and tokenising ─► risk rules ─► customer authentication
              │
              ▼
        Rail (one per method; sandbox now, a real bank or network adapter later): authorise, capture, refund, report
              │
              ▼
        Processor records the captured payment on the order ─► the order flow as built (compliance, crypto settlement)
        Processor ledger: customer money in transit, merchant balance, fees ─► daily report ─► reconciliation
```

## Safety rules for payment details (sample)

- **Test cards only.** The processor accepts only a published list of test card numbers and test UPI addresses. Any
  other number, even a valid-looking one, is refused before it is stored or logged.
- **Never store or log a card number or security code.** Only a token, the last four digits and the brand are kept.
- **Card details stay on our page, for the sample only.** Merchants never see them. Our own card fields count as
  handling card data, so **no real card is ever accepted until the card fields sit on an isolated, certified origin, or
  on a certified provider's hosted fields.** That is a **hard launch blocker**; before 2026-11-28 it was "left out".
- **Card numbers, security codes and PINs are never stored**, and the design in which the gateway cannot store a card
  number stays. All payment data is kept in India.
- **Sandbox rails only.** A rail declares whether it is a sandbox one, and startup refuses any that is not, as it
  already refuses any mode but Sandbox and any live credential.

## The goal, and the road to it (restated 2026-12-01)

**Your goal:** "to make a payment gateway for crypto to fiat and fiat to crypto like the visa, mastercard kind of things."

| Direction | The customer pays | The merchant is settled | Status |
|---|---|---|---|
| Fiat to crypto | Rupees, by UPI, card, netbanking or bank transfer | Stablecoins, to the merchant's wallet | Built in the sandbox (M1, M2, M5) |
| Crypto to crypto | Stablecoins, to a deposit address | Stablecoins, to the merchant's wallet | Built in the sandbox (M8) |
| Crypto to fiat | Stablecoins, to a deposit address | Rupees, to the merchant's bank account or UPI address | Built in the sandbox (M9, with M8 as its first half); rupees that cannot be delivered are not returned to the customer yet (A11) |

**What "like Visa and Mastercard" means here** (an assumption; say if you meant something else). Visa and Mastercard are
card networks: licensed schemes that connect thousands of banks, with rules, fees and settlement between them. A start-up
does not become one. What it can be is the layer on top: it takes the customer's payment in whatever form, settles the
merchant in whatever form the merchant chooses, and does the risk checks, the books and the reconciliation in between,
over the existing networks. That is what this gateway is, and the two directions above complete it. A card that spends
crypto (a crypto-funded Visa or Mastercard card) is a further option. It needs a licensed card issuer as a partner, so it
is a question for the lawyer and for partner talks, not the next piece of code.

**What the second direction needed** (milestones M8 and M9 below, both built in the sandbox):

- A deposit address for each order on the network the customer chooses, watched for the transfer and its confirmations,
  with rules for too little, too much and too late; the paying wallet screened, and the data the Travel Rule asks for; a
  rejected payment refunded to the paying wallet.
- A rupee payout to the merchant: a bank account or UPI address the merchant registers, verified and cooled off like a
  settlement wallet; the stablecoin sold for rupees, and the rupees paid out, each step with its own history, retries and
  reconciliation.
- The hard rule does not change: all of it stays in the sandbox, and real money in either direction waits for a licensed
  route (see "Working assumptions" and [compliance-backlog.md](compliance-backlog.md)). We still never hold crypto
  ourselves; in the sandbox the simulated partner receives, sells and pays out.

**Recommended order:** the held-payments part of M2, then M8 and M9 (without them only one direction of the goal exists),
then M3 (refunds and disputes), M4 (balances, fees and the payout schedule, which M9 feeds), M5, M6 and M7. It was followed:
M1 to M6, M8 and M9 are built, in the sandbox (2026-12-28), and M7 remains.

## Milestones

Each is built in small commits with tests, mutation checks and a real run, and ends with a summary of what changed
and what depends on you.

| # | Milestone | Done when |
|---|---|---|
| M1 | **Processor core, with cards and UPI (test mode).** Payment attempts and their history; test-card and UPI catalogues; sandbox card and UPI rails; an OTP-style authentication step; the processor as the payment provider; checkout collecting payment details; its own settlement report. | A customer pays a rupee order by test card (with the OTP step) or UPI on our own checkout and the order proceeds exactly as today. Declines and failed authentication are handled. Reconciliation matches. |
| M2 | **Risk rules and declines.** Velocity and amount limits, country and card rules, a clear set of decline reasons, and risky payments held for the reviewer. Every threshold is a setting. Limits start conservative: a low cap per payment, a daily cap per merchant, a velocity limit, and a higher tier only after full business verification (KYB). The accountant and lawyer set the final numbers. | A suspicious payment is held, shown in the console and decided like any other. |
| M3 | **Refunds, partial captures and disputes.** Chargeback intake, evidence, and outcomes handled in the console. | A disputed payment is traced from the customer's claim to its outcome in the ledger. |
| M4 | **Merchant balances, fees and payout schedule.** Our fee rules, what each merchant is owed and when, settled as built (stablecoins). | A merchant's balance, fees and next settlement are shown and reconcile to the ledger. |
| M5 | **Netbanking and bank transfer.** Two more rails. | All four methods you chose work end to end. |
| M6 | **Merchant onboarding and dashboard.** Business verification, API keys and settings managed in the product, not in settings files. | A new merchant is onboarded, goes through verification and takes a test payment without anyone editing configuration. |
| M8 | **Customers pay in stablecoins.** A deposit address per order; the transfer and its confirmations watched on a simulated network; too little, too much and too late handled; the paying wallet screened; a rejected payment refunded to the paying wallet. | A customer pays an order in a stablecoin on a test network and the merchant is settled in stablecoins, with the books and the reconciliation matching. |
| M9 | **Merchants settled in rupees (crypto to fiat).** Merchants register a bank account or UPI address, verified and cooled off like a settlement wallet; the stablecoin is sold for rupees on a simulated exchange and paid out over a simulated payout network (IMPS, NEFT, RTGS, UPI), with retries, history and reconciliation. | A customer pays in stablecoins and the merchant is paid rupees in a test bank account, with the books and the reconciliation matching. |
| M7 | **Startup readiness pack.** Security review, load test, monitoring, and the licensing and compliance checklist below turned into a plan. | A written list of what remains between the sample and a first real merchant. |

### M1 result (built 2026-11-27, accepted 2026-11-28)

M1 is built, tested and accepted; M2 has started (below). It was done in small commits, each with tests, mutation checks and a
real run.

- **Payment attempts.** Every try to pay an order is kept with an append-only history in PostgreSQL. An order has one
  captured payment: the code and the database both refuse a second.
- **Test instruments only.** Simulated card and UPI networks accept the published test cards and addresses; anything
  else, even a valid-looking number, is refused and never kept. Startup refuses any rail that is not a sandbox rail.
- **The processor.** It takes what the customer typed, asks the network, handles the bank's one-time password or the UPI
  approval, takes the money and tells the order. A background sweep finishes what a crash or an outage left half
  done, and no step books a payment twice.
- **The payment provider by default.** Refunds, the daily settlement report and reconciliation all work through it. The
  earlier simulated partner is still selectable (`Gateway:Fiat:Provider=SandboxPartner`) and keeps its tests.
- **The hosted checkout.** It takes typed UPI and card payments, explains declines in plain words, and never puts what
  was typed back into a page, an address or a log.

Left out on purpose, and where it goes:

- Netbanking and bank transfer: M5.
- A currency check: the M2 risk rules now decline anything but rupees (2026-11-28); the rails themselves still do not check.
- An email when a payment has been stuck for long: built 2026-11-28 (see the change log). Before, it was only logged.
- Card details on their own isolated origin, like hosted card fields: a **hard launch blocker**. No real card number is
  accepted before it is done ([compliance-backlog.md](compliance-backlog.md)).

### M2: risk rules and declines (started 2026-11-28)

**WORKING ASSUMPTIONS:** the numbers below are conservative placeholders for the lawyer and the accountant to replace. Every
one is a setting under `Gateway:Risk`, and none is a statement of what the law requires.

The rules run when a customer starts a payment, before the payment network is asked, so a refusal always means nothing was
charged.

| Rule | What it does | Starting value (setting) |
|---|---|---|
| Currency | Only rupees are accepted. | INR (`AllowedCurrencies`) |
| Card's country | A card is accepted only if the bank that issued it is in one of these countries, as the card network reports it. A card whose country is not known is declined (the rule fails closed); UPI is domestic and is not checked. | India (`AllowedCardIssuerCountries`) |
| Cap on one payment | A payment above the cap is declined. | ₹25,000 (`MaxPaymentAmount`); ₹100,000 for a verified merchant (`VerifiedMaxPaymentAmount`) |
| Daily limit per merchant | What the merchant has taken or has in progress over a rolling 24 hours, with this payment, may not pass the limit. | ₹100,000 (`MerchantDailyLimit`); ₹1,000,000 for a verified merchant (`VerifiedMerchantDailyLimit`) |
| Velocity | One card or UPI address may be tried only so often, across all merchants (card testing), and so may one merchant's customers together. | 5 tries in 60 minutes (`MaxTriesPerInstrument`, `InstrumentWindowMinutes`); 60 tries in 10 minutes (`MaxTriesPerMerchant`, `MerchantWindowMinutes`) |

- **Verified merchants.** The higher tier is for merchants that have passed full business verification (KYB). A reviewer puts a
  merchant the gateway keeps itself on it, with a reason, once its business is verified (M6); one kept in the settings is named in
  `VerifiedMerchants`, which stays a person's word. Nobody is verified by default.
- **Decline reasons.** Each rule has its own code and its own customer wording, which says what to do next without giving
  the limit away. Because the network was never asked, those messages may say nothing was charged. A person sees which rule
  declined a payment in the attempt's history.
- **Holding risky payments came later** (third slice, below). These caps keep a rupee order far below the compliance
  amount threshold (5,000 USD), so before that only the wallet screening and the customer limits held a payment for review.

**Built (first slice):** the rules, their settings and the checks at startup, the declines recorded as attempts, the
merchant lock that makes two payments of one merchant be judged one at a time, the customer wording, and two indexes for the
look-ups.

**Built (second slice, 2026-12-02): the card's country.** The card network's answer about where a card was issued is kept with
each attempt (migration 022; it never changes afterwards), and the rule above declines a card issued anywhere else before the
network is asked, with its own code (`CARD_COUNTRY_NOT_ACCEPTED`) and wording that names no country. The sandbox's test cards
count as issued in India, and two more are issued abroad (United Kingdom, United States). Taking cards issued abroad is a
cross-border question for the lawyer (A12 in the compliance backlog); until then only cards issued in India are taken.

**Built (third slice, 2026-12-02): risky payments held after they are taken.** Right after a payment is taken, when the order is
screened, two more rules can hold it for the reviewer, with reasons beginning `RISK_` beside the screening's own:

| Rule | Holds a payment taken when | Starting value (setting) |
|---|---|---|
| Large payment | it is at least this much (`RISK_LARGE_PAYMENT`) | ₹20,000 (`HoldPaymentsFromAmount`); ₹75,000 for a verified merchant (`VerifiedHoldPaymentsFromAmount`) |
| After declines | its card or UPI address was declined, or failed the bank's check, at least this often in the instrument window up to it, with any merchant (`RISK_AFTER_DECLINES`). A customer refusing their own UPI request does not count. | 2 (`HoldAfterDeclines`, within `InstrumentWindowMinutes`) |

- The money is taken and booked (`FIAT_RECEIVED`), and nothing is bought for the merchant until a reviewer approves. A
  rejection goes the way of any held payment (frozen and reported, then released for refund); a payment held by these rules
  alone can also be refunded at once (below).
- The screening still runs: its decision keeps its own name, with `+risk-rules` added when these rules held the payment, so the
  history shows where each reason came from. A payment the screening rejected stays rejected.
- These are the processor's rules: a payment taken by the earlier simulated partner is never held by them.
- The held payments' alerts and console section need no change: such a payment is a held payment like any other.

**Built (fourth slice, 2026-12-02): refunding a payment held for risk.** A reviewer can refund a card or UPI payment that the
risk rules alone held (every reason `RISK_`) straight from review, with a reason (`POST /v1/review/orders/{id}/refund`, or
"Refund the customer" in the console). The order goes to a pending refund, the money goes back over the network it came by,
and the merchant is never settled. A payment the compliance screening held, even beside a risk reason, cannot be refunded this
way: it is rejected, then frozen and reported, as before. The database enforces the same rule (migration 023): it refuses the
decision for an order the screening ever held or rejected for a reason of its own. Whether refunding a suspected-fraud payment
without a report is always allowed is for the lawyer (A13 in the compliance backlog).

**M2's planned slices are built, in the sandbox:** hard declines before the network is asked (currency, the card's country,
caps, the merchant's day, velocity), holds for risky payments that went through (large, or after declines), and the reviewer's
decisions on them. Every threshold is a setting and a placeholder for the lawyer and the accountant to set.

### M3: refunds and disputes (started 2026-12-07, built 2026-12-16)

**WORKING ASSUMPTIONS** (the plan of 2026-12-07), for the lawyer and the accountant to confirm or replace. Every figure is a
setting, and none is a statement of what the law or the card networks require.

1. **Who pays a refund after the merchant is paid.** The gateway's processor returns the money to the customer at once, and
   the merchant owes it to the gateway from then on. A merchant may owe at most ₹50,000 at a time
   (`Gateway:Refunds:MaxOwedByMerchant`); a refund that would take it past that is refused. Taking what a merchant owes out
   of its later settlements comes with M4. Whether a payment aggregator may pay a refund before the merchant has paid it back
   is for the lawyer (A14 in the compliance backlog); how to account for it is for the accountant (D7).
2. **The gateway keeps its fee and the GST on it** when a merchant refunds, so no credit note is raised (D3).
3. **Refund window:** a payment may be refunded for 180 days after it was taken (`Gateway:Refunds:WindowDays`; A15).
4. **Disputes cover cards only** (3b, 3c). The disputed amount is taken when a dispute opens and owed by the merchant, and it
   comes back if the dispute is won. The sandbox charges no dispute fee.
5. **Evidence is text only** in the sandbox, and the card network's deadline is 7 days.
6. **No partial captures.** The price lock lasts 15 minutes and the payment is converted as soon as it is taken; a partial
   refund gives the customer the same result.
7. **A dispute the merchant leaves alone is lost** (3c). The merchant answers once, with text, or accepts, before the card
   network's deadline; at the deadline an unanswered dispute is lost, as the network counts it, and the gateway closes it by
   itself. The network rules after an answer, and may rule against the merchant at any time. A win gives the amount back and the
   merchant stops owing it; a loss leaves the merchant owing it.
8. **Staff only watch** (3c). A reviewer sees every merchant's disputes and the refunds waiting for the card network, and is
   alerted 48 hours before a deadline and when a refund has waited an hour. Whether staff may answer for a merchant is for the
   lawyer (A16).

**Built (first part, 3a, 2026-12-07): refunds after the merchant is paid.** A merchant refunds all or part of a card or UPI
payment of an order it has been paid for (`POST /v1/orders/{id}/refunds`, with an `Idempotency-Key`), in several parts if it
likes; `GET` lists an order's refunds.

- **The rules:** only a completed order whose payment the processor took; in the payment's currency; never more, in all, than
  was taken; within the window; within what the merchant may owe; and with a reason in the merchant's own words (plain text,
  at most 500 characters, never a card number). Each refusal has its own code. Refunds of one merchant are decided one at a
  time, on every instance.
- **Never twice:** the refund is recorded first, then the network is asked to return the money under the refund's own
  identifier (`gp_mrf_…`). If the network or the database fails, the refund stays pending and the background sweep finishes
  it; asking again returns the same refund. The sandbox networks themselves refuse to give back more than they took.
- **Books, report and reconciliation:** a refund is booked when the network has returned the money (`FIAT_REFUNDED`: what the
  merchant owes, paid out of the processor's clearing account), and the processor's daily report lists it at the network's
  time, so the daily reconciliation matches it.
- **The merchant is notified** of each step by webhook (`refund.status_changed`: pending, then succeeded), without the reason.
- **The database holds the same rules** (migration 024): refunds of one payment never come to more than was taken, even when
  two instances add them at once (the payment's row is locked); only a completed order's own captured payment, by the same
  merchant, in its currency; a reason never holds a card number; the history is append-only; and a payment the merchant has
  refunded any part of is never also given back in full by the gateway.
- **Known limits in the sandbox:** what a merchant owes only grows until M4 takes it out of settlements, so the ₹50,000 works
  as a limit for all time; and the simulated networks forget payments when the API restarts, so a refund of a payment taken
  before a restart stays pending and is tried again on every sweep (since 2026-12-30 no longer one to a card: for those the
  simulated network takes the gateway's word). A console view and an alert for refunds that stay pending fit with 3c's alerts.

**Built (second part, 3b, 2026-12-08): card disputes arrive.** When a customer's bank disputes a card payment, the card network
takes the disputed amount back from the processor at once and tells the gateway: its case reference, the payment's reference,
the amount, a reason and its deadline for the merchant's answer (7 days in the sandbox). The gateway records the dispute as
open, books it and tells the merchant. In the sandbox the simulated card network opens one when asked
(`POST /v1/sandbox/orders/{id}/dispute`, with an optional amount and reason); `GET /v1/disputes`, `GET /v1/disputes/{id}` and
`GET /v1/orders/{id}/disputes` show them.

- **Matching the notice:** the dispute names the payment by the reference the network gave when it approved it. A notice that
  matches no card payment the processor took is refused (`DISPUTE_PAYMENT_UNKNOWN`). One that matches two payments is not
  guessed at: nothing is recorded and a person has to match it (a network never gives two payments one reference).
- **The rules:** a card payment the processor took and kept, of an order the merchant was paid for, in the payment's currency,
  for more than nothing and no more than was taken. A payment is disputed once: the same notice sent again is the same
  dispute, and another case for a disputed payment is refused (`DISPUTE_ALREADY_OPEN`). Disputes and refunds of one merchant
  are decided one at a time, on every instance, under the same lock.
- **The money:** the network has taken the amount back, so the books show it at once (`CHARGEBACK`: what the merchant owes,
  paid out of the processor's clearing account), and the processor's daily report lists it on the day the network opened the
  dispute, under the network's case, so the daily reconciliation matches it.
- **No refund on top:** a disputed payment is never also refunded by the merchant (`PAYMENT_DISPUTED`) or given back in full
  by the gateway. A payment the merchant refunded in part can still be disputed; the network knows what it gave back, and the
  sandbox network takes at most what the customer has not had back. The database lets the gateway record what a real network
  took, up to all of the payment.
- **The merchant is notified** by webhook (`dispute.status_changed`, `Open`, with the amount, the reason and the deadline).
- **The database holds the same rules** (migration 025), also when a dispute and a refund or a full give-back of one payment
  are recorded at once on two instances, whichever comes first (each locks the payment's row first); a dispute's history is
  append-only and what it is never changes.
- **Known limits in the sandbox:**
  - What merchants owe for disputes counts against the ₹50,000 refund limit (4d, step 1): the limit is judged on what the books say
    the merchant owes, plus refunds still waiting for the network. What is owed is taken out of card and UPI settlements (4d,
    step 2) and out of payments made in stablecoins (4d, step 3).
  - A refund still waiting for the network when the payment is disputed stays pending: the network refuses to give back more
    than it has left, and the sweep tries again on every run. The alert for refunds that stay pending (3c) shows it.
  - A dispute of an order that is paid but not completed (its crypto not yet confirmed) is refused. A real network does not
    wait for that; what the gateway must do then is for the lawyer (A16), and 3c still refuses it.
  - The simulated card network forgets payments when the API restarts, so a payment taken before a restart cannot be
    disputed in the sandbox: the simulation is refused with `DISPUTE_NOT_SUPPORTED` and a message saying why.
  - The network opens a dispute without asking the gateway, as a real one does; the gateway records what it was told.

**Built (third part, 3c, 2026-12-16): the merchant's answer, the network's decision, the console and the alerts.** A dispute now
has a life after it opens. The merchant answers it once, in its own words, or accepts it (`POST /v1/disputes/{id}/evidence`,
`POST /v1/disputes/{id}/accept`); the card network then rules; and a dispute nobody answers is lost when its deadline passes.

- **The moves:** `Open`, then `UnderReview` once the merchant answers, then `Won` (the network rules for the merchant, which it
  does only on an answered dispute) or `Lost` (it rules against the merchant, which it may do on any dispute still going). An
  `Open` dispute is `Lost` when the merchant accepts it or the deadline passes. Won and lost are the end: a dispute the network
  has ruled on is not ruled on again (`DISPUTE_ALREADY_DECIDED`), though a ruling sent again for the way it already ended changes
  nothing. The merchant's answer is plain text (at most 5,000 characters, never a card number), given once while the dispute is
  open and before its deadline (an answer at the deadline itself is too late: `DISPUTE_DEADLINE_PASSED`); the same answer sent
  again is the same answer, and a different one is refused.
- **The money:** a win gives the disputed amount back to the processor and the merchant no longer owes it
  (`CHARGEBACK_REVERSED`); a loss books nothing more, so the merchant keeps owing what the network took. The processor's daily
  report lists a win on the day the network ruled, by its own clock (which need not be the day the dispute opened), under the case
  of the chargeback it undoes, so the daily reconciliation matches it.
- **The merchant is told** of every step by webhook (`dispute.status_changed`, with its cause) and sees its answer and the
  network's ruling in `GET /v1/disputes/{id}`. The answer is never in a notification.
- **The sandbox network rules when asked** (`POST /v1/sandbox/disputes/{id}/decide`, `Won` or `Lost`). What the gateway would
  refuse (a win for a dispute the merchant has not answered, say) is refused before the network is asked, so a refused
  simulation leaves the network as it was.
- **The gateway closes unanswered disputes by itself.** The payment worker's third sweep, after the payments and the merchants'
  refunds, closes up to `Gateway:Processor:SweepBatchSize` of them on each pass, the oldest deadline first. The three sweeps are
  guarded separately: one that fails is logged and tried again on the next pass, and a refund the network keeps refusing can
  no longer keep a dispute from being closed on time.
- **The reviewer console** (`GET /v1/review/disputes`, `/ended`, `/{id}`, `/{id}/webhooks`, `GET /v1/review/refunds/pending`)
  shows every merchant's disputes, the ones going with the nearest deadline first and the last 50 that ended, each with the
  merchant's answer and its history, and the refunds the network has not confirmed, longest first. A reviewer only watches.
- **Alerts** (`CardPaymentAlertChecks`): a dispute the merchant has not answered, with `DisputeDeadlineWarnHours` (48) or less
  left, is a warning; one still open `StuckPaymentAfterMinutes` (30) after its deadline is urgent, since the worker should have
  closed it within seconds; a refund the network has not confirmed `RefundPendingAfterMinutes` (60) after the merchant asked is a
  warning. The texts name the merchant, short ids and the time only, never an amount or the customer. The console marks the same
  disputes and refunds with the same two settings, so the two never disagree.
- **The database holds the same rules** (migration 026): a step is allowed only for its cause (an answer or an acceptance only
  before the deadline, the deadline's loss only at or after it); the answer is kept once, never changed, and is there exactly when
  the history says the merchant answered; the network's ruling is dated exactly when the history says it ruled; and a dispute
  that has ended never changes.
- **Known limits in the sandbox:**
  - The simulated card network forgets its payments, and so its cases, when the API restarts: asking it to rule after a restart is
    refused (`DISPUTE_NOT_SUPPORTED`) with a message that says why. The gateway's own record of the dispute is kept in PostgreSQL.
  - Evidence is text only, in one answer.
  - A refund still waiting for the network when its payment was disputed stays pending and may still go through after a win; the
    merchant cannot refund a disputed payment, even after a win. Both are for the lawyer (A16).
  - What a merchant owes for disputes counts against the ₹50,000 refund limit from M4 (4d), and 4d also takes it out of a
    merchant's settlements.
  - Staff cannot answer for a merchant or give a dispute up early (A16).

**Next:** M4, merchant balances, fees and the payout schedule. It is also where what merchants owe for refunds and disputes comes
out of their settlements and counts against one limit.

### M4: merchant balances, fees and the payout schedule (started 2026-12-16)

**WORKING ASSUMPTIONS** (the plan of 2026-12-16), for the lawyer and the accountant to confirm or replace. Every figure is a
setting, and none is a statement of what the law requires. All of it stays in the sandbox: the schedule only decides when a
simulated stablecoin transfer to the merchant's wallet is sent.

**Where it starts.** One set of fee rules for every merchant (`Gateway:Pricing`: a 1.5% service fee, 18% GST on the fee, a 0.5%
spread). Every payment settles the moment its crypto is bought, as one transfer. No merchant has a balance: the books know what a
payment owes its merchant only for the seconds before the transfer. What merchants owe for refunds and disputes only grows.

1. **Terms live with the merchant's other settings** (`Gateway:ApiKeys:Clients:N:Fees` and `...:SettlementSchedule`), and, for a
   merchant the gateway keeps itself (M6), in its account, where a reviewer sets them. A merchant can read its own terms and cannot
   change them. A merchant with none gets the global rules.
2. **Fee terms.** A merchant's percentage replaces the global one. An optional fixed fee and an optional minimum fee are in
   rupees; the minimum is a floor on the percentage fee plus the fixed fee. GST stays at the global rate and is charged on the
   whole fee. Fixed and minimum fees apply to payments priced in rupees (the only currency cards and UPI take here); a payment
   priced in another currency pays the percentage only.
3. **Schedule.** `Immediate` (as built, and the default) or `Daily`: a payment whose crypto was bought up to the day's cut-off
   (a time of day, UTC) settles at that day's cut-off plus N days (0 to 30); one bought after the cut-off settles a day later.
   Calendar days, no bank-holiday calendar. Holding a merchant's money for days is for the lawyer (A4).
4. **The schedule covers settlements in stablecoins** (card and UPI orders, and payments made in crypto). Payments paid out in
   rupees (M9) go out as soon as the exchange and the payout network confirm, as today.
5. **A payment waiting for its settlement is not complete**, so it cannot be refunded or disputed until it settles, as today.
6. **Balances come from the ledger, which does not change.** Each entry is tied to a merchant through its order or payment.
   What a merchant owes (`receivable_from_merchants`), what is waiting to settle (`payable_to_merchants`), the fees and the GST
   are read from the entries, and a check shows that the merchants' figures add up to the ledger's own totals.
7. **What merchants owe is taken out of settlements** (4d), as crypto worth the rupees owed at the order's market rate, never
   more than the payment settles. The gateway keeps that crypto, and the books set the debt against what it owes the merchant
   through a clearing account in both currencies. Disputed amounts count toward the ₹50,000 limit. A merchant that owes and has
   no settlement to take it from is flagged to the reviewer; a reviewer cannot record repayments or write debts off yet (D8).

**Plan, in five slices** (each with tests, a breakage check, a real run where it shows something, a signed commit and CI):

- **4a Fee terms per merchant:** the terms, checked at start-up, used by every quote, shown to the merchant.
- **4b Balance and statement:** a merchant reads its balance and a statement; a check that the merchants add up to the ledger.
- **4c Payout schedule:** payments wait until due; the merchant sees when; a waiting payment is not "stuck".
- **4d What merchants owe:** disputes count toward the limit; the owed amount is taken out of settlements.
- **4e Console, alerts, docs and a real run.**

**Built (first part, 4a, 2026-12-16): fee terms per merchant.** A merchant's settings can carry `Fees` (`ServiceFeeBasisPoints`,
`FixedFee`, `MinimumFee`); each replaces only its own part of the gateway's rules, and a merchant with none is quoted as before.
The fee is the percentage (rounded up) plus the fixed fee, never less than the minimum, with the GST charged on the whole fee.
The fixed and the minimum fee are in rupees, so they apply to payments priced in rupees (card and UPI orders, and payments in
crypto priced in rupees, converted at the quote's market rate and rounded up); a payment in another currency pays the percentage
only. The gateway's own rules take the same two figures (`Gateway:Pricing:FixedServiceFee` and `MinimumServiceFee`, 0 to start).
They are checked when the API starts, are read through the merchant directory (`MerchantDirectory`, which answers from the
merchant's settings and, since M6, from the accounts the gateway keeps itself), are applied when a quote is made, and are marked on
the quote's pricing version (`sandbox-2/acme`). A merchant reads its terms with `GET /v1/pricing`. Nothing in the database changed.

**Built (second part, 4b, 2026-12-18): a merchant's balance and statement.** `GET /v1/balance` and `GET /v1/statement` show a
merchant what the gateway is holding for it (`waitingToSettle`, the payable account) and what it owes the gateway
(`owedToGateway`, the receivable account), and over a period (India days, the last 30 by default, 366 at most) the opening and
closing balances, the totals by type and the movements, a page at a time. Every figure is read from the ledger's entries, tied
to a merchant through the order or payment they belong to (a join: no new column or table, so the database did not change). Five
accounts are shown to the merchant (payable, receivable, service fees, GST and network fee) and the gateway's own margin (spread,
exchange gain or loss) is kept out; a line none of the eight named types explains is shown as `Other`. The reviewer's ledger check
also reports whether every entry that touches one of those accounts belongs to a merchant (`merchantsAddUp` and
`unattributedEntries`); the console shows it as a tile (4e, below). **Known limits:** a payment in crypto settled in stablecoins (M8) was posted
as one entry with no payable leg, so it showed its fee, GST and network fee but no settlement rows (4c, below, split it into due
and sent); the fee kept from a customer's refund of a payment in crypto is shown as `Other`; a statement reads a merchant's whole
history, which wants a stored balance before real volumes.

**Built (third part, 4c, 2026-12-18): the payout schedule.** The gateway's default (`Gateway:Settlement:Schedule`) and a
merchant's own (`SettlementSchedule` on its API client, each of `Mode`, `CutOff` and `DelayDays` optional and replacing only
itself) say when a merchant is paid once the stablecoins its payment is worth have been bought: `Immediate`, or `Daily` with a
UTC cut-off and a delay of 0 to 30 days (assumption 3). They are checked when the API starts, worked out in the domain
(`SettlementSchedule.DueAt`), and a merchant reads its own with `GET /v1/settlement/schedule`. The time a payment falls due is
fixed once and kept on it as `settlementDueAt`, so changing a schedule moves only later payments. A card or UPI order gets it
when its crypto is bought and waits in `CryptoPurchased`; a payment made in a stablecoin gets it on the gateway's first look at it
once it is ready to settle, and is booked then in two steps, `CRYPTO_SETTLEMENT_DUE` (the fee and GST are taken, the rest is held
for the merchant) and, when it is sent, `CRYPTO_SENT`. The domain refuses an early send and the database does too (migrations 027
and 028, guards OR003 to OR008); the sweep sends a payment on its first run at or after the time and saves nothing before. A
waiting payment is not stuck: the payout alert counts from the later of the approval and the day the merchant falls due. A
merchant's balance gains `nextSettlementAt`. Payments paid out in rupees are not scheduled (assumption 4). **Known limits:** the
sweep reads every waiting payment on each run (it wants a "due by" filter at volume); the cut-off is in UTC with no holiday
calendar; a waiting card or UPI order cannot be refunded or disputed (assumption 5; A16); a late card or UPI order is reported by an
alert (4e, below); `nextSettlementAt` is read apart from the books.

**Built (fourth part, 4d, steps 1 to 4, 2026-12-18 to 2026-12-20): what merchants owe.** Step 1: the ₹50,000 limit on what a
merchant may owe is judged on the books (refunds and card disputes, less what was won back or repaid) plus refunds still waiting
for the network. Step 2: what a merchant owes is taken out of its card and UPI settlements (assumption 7). When an order falls
due to be paid, the gateway decides once, under the lock on the merchant's refunds and disputes, how much of the stablecoins it
would send go to the merchant's debt in the currency the customer paid (`SettlementSetOff`, kept on the order as `set_off`):
the debt at the payment's market rate, rounded down, when the settlement covers it, and otherwise the whole settlement, repaying
what it is worth rounded up and never more than was owed, so the merchant is never charged more than it owes and the gateway
carries the rounding. The decision is saved before anything is sent, also when it takes nothing, so a send repeated after a
failure sends the same amount. The rest is sent; a settlement taken whole leaves nothing to send and the order goes straight to
`Completed` (`SETTLED_BY_SET_OFF`). The books: `SETTLEMENT_SET_OFF` takes the crypto out of what is payable to the merchant and
the debt out of what it owes, each through the gateway's clearing account (`assets:merchant_set_off_clearing`) in its own asset;
`CRYPTO_SENT` then pays out only the rest; an order settled whole gets `SETTLEMENT_CLOSED`, which keeps the network fee the quote
charged, as a send would have. The crypto kept stays in the custodian's wallet, owed to no one. A merchant sees it on the order
(`setOff`) and in its statement (`SettlementSetOff`, `OwedRepaid`). The database holds the rules (migration 029, OR009 and OR010):
the set-off is written once, only while the order waits to be sent, in the order's own two assets and never more than the
merchant would be sent; an order is sent only after it is decided, for exactly what is left, and completed without a send only
when all of it was taken and not before the merchant fell due. Step 3: payments made in stablecoins (M8) are set off the same way
(`set_off` on the payment, migration 030, OR011 and OR012). When a payment falls due the decision is made once, under the same
lock, and saved before the transfer; the merchant is sent the settlement less what was taken (`CRYPTO_SENT` pays out only the
rest, since the payment's books already split what is due from what is sent), and a settlement taken whole takes the payment from
`ReadyToSettle` straight to `Completed` (`SETTLED_BY_SET_OFF`) with `SETTLEMENT_SET_OFF` and `SETTLEMENT_CLOSED` entries. The
merchant sees `setOff` on the payment next to its `settlement` (the transfer that was really sent), and the custody partner's
report still matches the books, because the books record the transfer for what it sent. The database refuses a payment's
set-off that changes, is written at any other time than while it waits to be sent, or takes more than the settlement, and a send
or a close that does not match it. Step 4: a merchant that owes and has no settlement to take it from is flagged to a reviewer
(assumption 7). A merchant paid as soon as it sells always owes something for a moment before its next settlement takes it, so the
flag is for a debt that stays: `MerchantBooks.OwedSince` works out from a merchant's entries when its present debt began (the
movement that took what it owes above nothing; repaying part of it, or owing more on top, does not begin a new one), and
`MerchantAccountService.ListOwingAsync` lists the merchants that owe (`IMerchantLedger.ListOwingAsync`: in PostgreSQL one grouped
query over the receivable account, joined to the merchants' orders and payments), the one that has owed longest first, with what
each owes in each currency, since when, and when its next payment falls due (`nextSettlementAt`; none means nothing waits to take
the debt from). A reviewer reads it at `GET /v1/review/merchants/owing`. `MerchantDebtAlertChecks` warns when a merchant has owed
`Gateway:Alerts:MerchantOwesAfterDays` (7, 1 to 365: a working assumption until the lawyer says how long the gateway may wait, A4)
and none of its payments is waiting to be paid out; the text names the merchant and the days, never an amount. A reviewer cannot
record a repayment or write a debt off yet (D8), so the debt stays on the books until a settlement takes it. **Known limits:**
payments paid out in rupees (M9) are not set off, because they are sold and paid through the exchange and the payout network
rather than sent in a stablecoin; a debt in a currency the payment was not made in is left for one that is; a settlement taken
whole keeps the quoted network fee though nothing was sent, which is the accountant's to confirm (D8); two settlements cannot take
the same debt only because they take the same lock, which holds across instances in PostgreSQL; the list of merchants that owe
reads each owing merchant's whole history to find since when (as a statement does), which wants a stored balance at volume.

**Built (fifth part, 4e, 2026-12-21): the console, an alert for a late order and the reconciliation line.** Step 1:
`OrderPayoutAlertChecks` reports a card or UPI order whose crypto was bought and whose merchant fell due to be paid
`Gateway:Alerts:StuckPaymentAfterMinutes` (30) ago or more and has not been paid, as URGENT (key `order:stuck:{orderId}:payout`):
the gateway's sweep sends within seconds, so the custody partner or the database is down, or the merchant has no wallet the crypto
can go to. An order only waiting for its due time is never reported, however long: the wait is counted from the
time the merchant fell due, so a merchant on a daily schedule is not reported for the days its payment was meant to wait, and an
order with no due time (bought before schedules existed) is counted from its last change. The text names a short
order ID, the merchant and the time, never an amount or a customer; at most 200 orders are named, the longest wait first. The
email's summary (`AlertKeys`) names the new kind and the merchants that owe with nothing to take it from, and the wording of a
length of time (`AlertText.Length`) is shared with the card payments' checks. Nothing in the database changed. Step 2: the
console lists the merchants that owe (`GET /v1/review/merchants/owing`, in the order the server gives: the one that has owed
longest first, never sorted by the page) with a tile that counts them and says how many have owed too long, marked by the
alert's own rule (nothing waiting, and owed `MerchantOwesAfterDays` or more, on the server's clock; the setting reaches the page
as `alerts.merchantOwesAfterDays` in the status), and a "Merchants' books" tile that says whether the merchants' figures add up
to the ledger (`merchantsAddUp`) and how many entries belong to no merchant. The reconciliation line now names the newest day
checked clean: it named the first clean run in the list, which is the run made last, so a day checked again after a newer one
was named instead of the newest. **Known limits:** an order whose crypto has not been bought yet (paid for, but the sweep cannot
buy it) has no alert of its own; the check reads every order waiting to be paid out on each pass (it wants a "due by" filter at
volume, as the sweep does); a reviewer cannot record a repayment or write a debt off from the console (D8).

**M4 is built.** **Next:** M5, netbanking and bank transfer (the last two payment methods), then M6 (merchant onboarding and
dashboard) and M7 (the startup readiness pack).

### M5: netbanking and bank transfer (started 2026-12-21, built 2026-12-22)

**WORKING ASSUMPTIONS** (the plan of 2026-12-21), for the lawyer, the accountant and the partner bank to confirm or replace.
Every figure is a setting, and none is a statement of what the law or the banks require. All of it stays in the sandbox: there is
no real bank, a "bank" is a name on a test list, and a customer's approval at it is a button on the checkout.

**Where it starts.** Two payment methods, card and UPI, each a rail behind the one processor. The processor, the risk rules,
refunds, the books and the settlement do not care which method a customer used.

**Netbanking (built, 5a).**

1. **Built like UPI.** The customer picks a bank on our checkout. The rail starts the payment and asks the customer to approve it at
   their own bank (`BANK_APPROVAL`); the bank's answer authorises or declines it; the processor captures it as for any method.
2. **We keep only the bank's name.** All that is kept of a netbanking payment is the bank's name, as the instrument's label: no brand,
   no last digits, no issuing country, and never a bank login, which is typed only at the customer's own bank. The database refuses a
   netbanking payment that has a brand or last digits, and any name that looks like a card number.
3. **Four test banks, and only those.** The checkout lists exactly the rail's own banks: `sandbox-bank` approves; `sandbox-bank-low`
   (the customer approves, the bank declines: `INSUFFICIENT_FUNDS`); `sandbox-bank-silent` never answers (the payment times out);
   `sandbox-bank-offline` cannot be reached (`RAIL_UNAVAILABLE`). Any other code is refused (`TEST_BANK_ONLY`), exactly as written and
   never repeated back. The "bank's page" is two buttons on the checkout, Approve and Decline, with nothing to type, and it says it
   is a sandbox stand-in.
4. **Risk.** A bank's name is shared by all its customers, so the rules that count the tries or the declines of one card or address
   do not apply to a bank (`MaxTriesPerInstrument`, and holding a payment after earlier declines of the same instrument). The cap on
   one payment, the merchant's daily limit and its velocity limit apply as to every method.
5. **Refunds and disputes.** A merchant's refund of a netbanking payment goes back through the bank, as a UPI refund does. Disputes
   stay card-only: a netbanking payment is refused as `DISPUTE_NOT_SUPPORTED`.
6. **Database.** Migration 031 allows the new method and kind of approval, and adds two rules: a netbanking payment has no brand or
   last digits, and only a netbanking payment waits for a bank's approval. Attempts already stored are unchanged.

**Bank transfer (built in 5b to 5d, on the working assumptions of items 7 to 13).**

7. **Instructions, not a login.** The checkout shows where to send the money: the beneficiary (a placeholder name), a **virtual
   account number made for this one payment attempt**, its IFSC and bank, the exact amount, the deadline, and the networks that may
   be used (IMPS, NEFT, RTGS).
8. **The virtual account is the payment reference.** A credit is matched to a payment by the account it was sent to, never by a
   remark the customer types. It is accepted only when its account exists, its attempt is still waiting, the amount is exact and the
   order can still be paid. Anything else is returned to the sender, with a reason (unknown reference, wrong amount, late or closed,
   already paid, order closed); nothing is guessed.
9. **The window.** A transfer attempt waits longer than the 10 minutes of a card or UPI attempt, but never past the order's payment
   deadline (15 minutes by default). Whether a real NEFT credit can arrive inside it is for the partner bank (A17): a late credit is
   returned.
10. **Credits arrive by a feed** that the processor's sweep polls, read at least once and acknowledged, each credit handled once by
    its id.
11. **Books.** A matched credit is booked as money received, as for any method. An unmatched credit is held in its own liability
    account until it is returned; both appear in the daily report and the reconciliation.
12. **The sandbox bank** limits each network as placeholders (IMPS up to ₹5,00,000, RTGS from ₹2,00,000, NEFT any amount) and delays
    credits; a sandbox endpoint and checkout buttons stand in for the customer's bank app.
13. **Refunds** of a transfer go back to the sending account through the rail; disputes stay card-only.

**Slices.** 5a netbanking end to end (built). 5b the core of bank transfer with its PostgreSQL storage: virtual accounts, the credit
feed, matching, returns and the books (migration 032). 5c bank transfer on the checkout, the sandbox transfer endpoint and refunds
of transfers. 5d the console section, alerts and reconciliation. 5e docs, a real run with pictures and the summary. The storage is
part of 5b rather than a slice of its own, so that the in-memory and the PostgreSQL modes never differ between two commits.

**Built (first part, 5a, 2026-12-21): netbanking.** `PaymentMethod.Netbanking` and `ChallengeKind.BankApproval` join the domain; the
rail is `INetbankingRail` (`SandboxNetbankingRail`, `sandbox-netbanking-network`), whose `Banks` the checkout lists, so the page and
the rail cannot disagree; the processor is unchanged, as it never reads what a challenge means. `PaymentInstrument.IdentifiesCustomer`
says whether an instrument is one customer's (a card or a UPI address) and the risk rules count tries and declines only for those.
The checkout has a "Pay with netbanking" form (a bank list and one button), a step "Approve the payment at your bank" that updates by
itself, and the test banks in the sandbox help. **Known limits:** no real bank is reached; a real bank page means sending the
customer to the bank and receiving its signed return, which is for the partner bank (A17); the sandbox's four banks are a test list.

**Built (second part, 5b, 2026-12-22): the bank transfer core.** Migration 032 and the credit store (5b-1); the rail port
(`IBankTransferRail`), the sandbox bank (`SandboxBankTransferRail`) and the account lookup (5b-2a); and the processor (5b-2b),
which starts a transfer with `BankTransferInput`, reads the bank's feed first in every sweep, and takes each credit through
received, matched or held, applied or returned, one step at a time. The window is `Gateway:Processor:TransferWindowMinutes`
(30, never past the order's deadline). A payment is dated when the money reached the bank, so money that came in time is honoured
even when it is noticed later; money that did not is sent back. Matched money is never ended, replaced or given up. **Known
limits:** NEFT's half-hour batches rarely fit a 15-minute order window, so a
NEFT transfer needs the windows raised; the sandbox bank forgets its accounts and credits when the API restarts; the sweep has
no "due by" filter yet; the bank's limits, delays and feed are placeholders for the partner bank (A17).

**Built (third part, 5c, 2026-12-22): bank transfer on the checkout.** The page offers it, shows the account made for the
payment with copy buttons, warns about NEFT, and says what became of money that paid nothing (sent back or being sent back, with
the bank's reference). In the sandbox the page's two buttons and `POST /v1/sandbox/orders/{id}/bank-transfer` send the money, and
the gateway reads the bank at once. Refunds of a transfer go back through its rail, by the merchant or by a reviewer of a payment
held for risk; disputes stay card-only. Migration 033 indexes held money by order. **Known limits:** the page names only the latest
money that paid nothing; no real bank is reached.

**Built (fourth part, 5d, 2026-12-22): seeing and checking bank transfers.** The reviewer console lists the money that arrived
by bank transfer and is not finished with, and the money sent back last (`GET /v1/review/bank-credits` and `/returned`). Alerts
report it when it waits too long: urgently while a customer's money is not matched or its payment not completed (30 minutes), as a
warning while money that pays nothing has not gone back (60 minutes). The daily reconciliation checks the bank's statement against
the gateway's record of each credit, return and refund, so money the bank's feed lost is found the next morning. No database
change. **Known limits:** the console shows this money but cannot act on it; the sandbox bank forgets when the API restarts; what
statement a real bank gives is for the partner bank (A17).

**Built (last part, 5e, 2026-12-22): M5 checked as a whole.** The container check CI runs on every push now also pays an order by
netbanking and one by bank transfer on the hosted page, through the HTTPS proxy and PostgreSQL, after a wrong amount that must go
back, and compares the restored backup with those payments and transfers. The console says a held payment may have been paid by any
method, and the documents say what is built. In one run on PostgreSQL, a customer paid an order by each of the four methods on a
phone-sized page and every order completed; part of each was refunded, and the ₹2,000 the merchant then owed came out of the
settlement of a later bank transfer; a wrong amount and a second transfer went back; a ₹20,000 transfer waited for a reviewer; the
ledger balanced, the merchant's figures added up to it, and every notification arrived in order and verified. When the day ended,
every provider's day was clean: the processor's 15 movements, the custody partner's 6 and the 9 on the bank's statement all matched.
The API was then stopped and started again on the newer build: every order and the balance were as they had been, the reviewer
approved the waiting transfer and it completed, and new payments were taken. **The run found one fault, now fixed:** a transfer that
could not be completed was reported twice, and one of the two said the gateway gives an approval up after 24 hours, which is never
true of money that has already arrived. `AlertChecks` now leaves an approved bank transfer to `BankTransferAlertChecks`, so one stuck
payment is one problem.

**M5 is built: all four methods work end to end, in the sandbox.** What all of it still leaves open:

- **No real bank is reached.** A real bank's page and its signed return, an account for each payment, a feed of the money that
  arrives and a daily statement are for the partner bank (A17), as are which banks, what they charge and what they limit.
- **NEFT rarely fits.** It is paid in half-hour batches and the customer has 15 minutes, so a NEFT transfer usually goes back.
- **RTGS cannot be used yet.** It carries ₹2,00,000 and more, above the cap on one payment (₹25,000, or ₹1,00,000 for a verified
  merchant), so the page offers IMPS and NEFT until the caps are raised.
- **The sandbox networks forget when the API restarts.** A real network would not. The gateway's own records are kept (with
  PostgreSQL), but in the run a netbanking approval begun before the restart failed, and the customer paid by trying again; money sent
  to an account made before the restart was matched but could not be taken; and a refund of a transfer paid before it stayed pending.
  The gateway keeps trying the last two, and each is reported to a person once it has waited too long.

**Next:** M6, merchant onboarding and dashboard, then M7, the startup readiness pack.

### M6: merchant onboarding and dashboard (started 2026-12-22, built 2026-12-28)

**WORKING ASSUMPTIONS** (the plan of 2026-12-22), for the lawyer and for you to confirm or replace. None is a statement of what the
law requires. All of it stays in the sandbox: the businesses that can be verified are names on a published test list, and no real
person's or company's papers are ever asked for.

**Where it started.** A merchant was an entry in the gateway's settings (`Gateway:ApiKeys:Clients`): its ID, the hash of its key, its
name, return address, webhook, fees and payout schedule. Another setting listed who is verified (`Gateway:Risk:VerifiedMerchants`).
Adding or changing a merchant meant editing the settings and restarting the gateway.

1. **Merchants in settings keep working, unchanged.** New merchants are kept by the gateway itself, in its storage. The two never
   share an ID: a new merchant cannot take the ID of one in the settings, of an earlier one with payments in the books, or a
   reviewer's name, and the gateway does not start if its settings name a merchant it already keeps.
2. **Staff invite; nobody signs up by themselves.** A reviewer opens the account and hands over a one-time link that lasts 7 days. The
   gateway sends no email to merchants. A merchant that loses its password or phone gets a new link. Open sign-up is a later choice.
3. **No payments until the merchant is active.** An account goes from onboarding to active once its business is verified and a
   reviewer agrees, and can be suspended and resumed. Every step is kept with who did it, when and why. Closing an account for good
   is not built: what must happen to its money and records first is a question for the lawyer.
4. **Suspended means no new business.** No new quotes, orders or payments in crypto. For an order made earlier, the checkout says that
   the merchant cannot take payments and offers no way to pay, and a try is refused before any payment network is asked. New wallets,
   payout accounts, API keys and webhook changes are refused too. What had already begun goes on: a payment the customer had started,
   money sent to a payment's own bank account, and crypto sent for a payment made earlier. The merchant can still read everything,
   refund its customers, answer disputes and withdraw a wallet, a payout account or a key, and money already taken is settled as usual:
   whether the gateway may hold it back is a question for the lawyer (A4).
5. **The higher limits are given to one merchant at a time**, by a reviewer, with a reason, and (from 6c) only with a verified business.
   Every merchant passes the same check, whatever its limits: lighter checks for small merchants are a question for the lawyer. The
   settings list still works for the merchants in the settings.
6. **Fees, the payout schedule and the merchant's name are set by staff**; the merchant reads them. The name is not the merchant's to
   change because the holder of a bank account is compared with it: someone who got into a merchant's sign-in could otherwise make
   it match their own account.
7. **API keys belong to the merchant.** Only the merchant's own signed-in person can make one. It is shown once and kept only as a
   hash, with its last four characters, a label and when it was last used. Staff never see a key; they can only revoke one. A stolen
   API key cannot make another key or change the webhook, because those need the signed-in person.
8. **Secrets the gateway must read back** (a webhook's signing secret, a merchant's authenticator secret) are encrypted before they are
   stored, with a key taken only from an environment variable (`Gateway__Secrets__Key`), so a copy of the database does not reveal
   them. The key can be replaced without losing what the old one encrypted.
9. **Business verification is simulated.** A stand-in for a verification company knows a published list of test businesses: clean ones,
   ones that need a person, and ones it cannot find or that are on a sanctions list. The verification company holds the papers; the
   gateway keeps its reference, a masked form of the identifiers and the result.
10. **One reviewer may both invite and approve.** Whether approval needs a second person is for you and the lawyer.
11. **A clear answer needs nobody to accept it** (6c). A business registered under the merchant's own name, about which nothing is found, is
    verified at once; a reviewer still activates the account. Anything else waits for a reviewer. A business on a sanctions list, or whose
    owner is, can never be approved. An approval can be taken back only when the merchant is not active and is on the standard limits,
    so that an active merchant always has a verified business.
12. **The merchant is told the outcome, never the reason** (6c): not what was found, not why a reviewer decided so, not who did. What must
    be said to it, and what must not, is a question for the lawyer.
13. **A signed-in person may do on the page what the merchant's server may do with a key** (6d): refund a payment, answer or accept a
    dispute, add or withdraw a wallet or a payout account, under the same rules and limits. Taking payments stays with the server. The page
    asks once more before anything that cannot be taken back. It asks for no new code, not even to change where money goes; a new wallet or
    account waits out its 24 hours as before.
14. **The page shows of a customer what the merchant's server knows already** (6d): the customer ID the merchant gave, the amounts and where
    the payment stands. How the customer paid is shown without who they are (`Visa ····1111`, `a···@okbank`). A payment under review is
    "On hold", never why.
15. **What we owe a merchant is not paid out by itself** (6d). A merchant can win a dispute after its amount was taken out of a payout. The
    amount then counts against what the merchant owes next, and its page says so. Whether and when it must be paid out is a question for the
    lawyer and the accountant.

**Slices.** 6a merchants kept by the gateway: the account with its history, API keys, terms and tier, one directory that answers for
the merchants of the settings and of the storage alike, payments only for active merchants, and the reviewer's API (migration 034).
6b the merchant signs in: the invitation, a password and an authenticator app, and a page for its API keys, webhook and return
address, with the secrets among them encrypted (migrations 035 and 036); the console opens and invites merchants. 6c business verification on test
businesses, the reviewer's decision and the higher tier (migrations 037 and 038). 6d the merchant's dashboard: balance, payments,
refunds, disputes and payouts. 6e docs, a real run with pictures and the summary.

**Built (first part, 6a, 2026-12-22): merchants kept by the gateway.** A reviewer opens a merchant's account through the API
(`/v1/review/merchants`), activates, suspends and resumes it, and sets its name, its limits, its fees and its payout schedule,
each time with a reason. Nothing is edited in the settings and nothing restarts: a change counts from the next request, on every
instance. Everything done to an account stays in its history. Migration 034 keeps the account, the history and the API keys, and
the database refuses what the code refuses. Every part of the gateway asks one place about a merchant (`MerchantDirectory`), so
a merchant in the settings and one kept here are treated alike. Only an active merchant takes payments: the check is made for a
quote, an order, a payment in crypto, and each time a customer starts to pay. The code that makes, shows and revokes API keys is
built and tested, and the API accepts such a key; the merchant's own page for them comes in 6b. The nightly backup check now
asks the database which tables must never lose a row, instead of keeping a list of eight: it compares 32, the merchants' among
them. **Known limits:** an account opened here cannot be used from outside until 6b, because only the merchant can make a key;
it has no webhook and no return address until then. Activating an account is the reviewer's own word until 6c. A merchant in the
settings cannot be suspended, only taken out of them, after which its customers cannot pay. A checkout page left open does not
notice that a merchant was resumed until it is loaded again. Accounts cannot be closed, the list shows every merchant at once,
and the console has no page for merchants yet.

**Built (second part, 6b, 2026-12-23): the merchant's own sign-in and settings.** Staff make a merchant a link on the console; it works
once, for 7 days. The merchant opens it on `/merchant`, chooses a password and adds the account to an authenticator app, and from then
on signs in with its ID, its password and a code. There it makes and revokes its API keys, says where its notifications go and gets
the secret they are signed with, and sets the address its customers return to. The console has a section for merchants: open an
account, make the link, activate, suspend and resume, change the name, the limits and the terms, take away a sign-in, a webhook or a
return address, and revoke a key, each with a reason; it shows a merchant's whole history. So a merchant is taken on and takes a test
payment without anyone editing a setting (6c puts the check of its business in between). Reviewers and merchants sign in with the
same code; the difference is that a wrong password never pauses a merchant's sign-in, because its ID is no secret and anyone could
keep it out. What the gateway must read back is encrypted with `Gateway__Secrets__Key`, which can be replaced without losing anything.
A merchant's notifications go only to addresses on the public internet, checked at each connection. Migration 035 keeps the links, the
sign-ins, the sessions and their log, and migration 036 the webhook and the return address.
**Known limits:** a merchant has one sign-in, not one for each of its people, and no recovery codes: with a lost phone it asks for a new
link. Until a link is used, whoever has it can set up the sign-in, so it must reach the merchant and nobody else. Making a key asks for
no new code. Reloading the page signs the merchant out. The merchant cannot see on its page whether its notifications arrive; staff can.
A merchant in the settings has no sign-in and stays as it is.

**Built (third part, 6c, 2026-12-23): business checks.** On its page a merchant sends the number its business is registered under. A
stand-in for a verification company (`IBusinessVerifier`) answers with the name the business is registered under and what it found. In the
merchant's own name with nothing found, the business is verified at once; otherwise it waits for a reviewer, who approves or rejects it on
the console with a reason, and may take an approval back later. Activating a merchant, resuming it and the higher limits now need a
verified business, in the code and in the database (migration 038), also when an approval is taken back at the very moment the merchant is
activated. Of a business the gateway keeps a masked number, the registered name, the findings, the company's reference and every
decision (migration 037); never the whole number and no papers. The merchant sees only whether it is being looked at, verified or not
accepted. A business that has waited 18 hours for a reviewer is reported by email. Only eight published test businesses can be checked;
any other number is refused before it goes anywhere.
**Known limits:** nothing repeats a check later. A new name for the merchant is not compared with its business. The gateway does not say
when two merchants send the same business. The merchant is not told of a decision; its page shows it. A real company often answers later
and not at once, which needs a state of its own ("being checked") and a way for the company to call back. Merchants that were active before
stay active until they are suspended, and those in the settings are not checked.

**Built (fourth part, 6d, 2026-12-25): the merchant's dashboard.** The page has five parts now. **Home** says what we hold for the merchant,
what it owes us, when the next payout is due, which disputes wait for its answer, and, before the first payment, what is still missing.
**Payments** lists orders and payments in crypto together, newest first, and finds one by its whole ID or by the customer's. One payment shows
its steps, how the customer paid, the fees, what the merchant gets, its refunds and its dispute; there the merchant refunds it, up to the
amount the page works out, and answers or accepts the dispute. **Disputes** has those that wait first, nearest deadline first. **Payouts** has
the wallets and payout accounts, to add and to withdraw, and the statement of any days up to a year. **Settings** is what the page was before.
The page reads and acts through `/v1/account/...` with the same services as the merchant's API key, so both follow the same rules. A suspended
merchant still reads everything, refunds, answers disputes and withdraws a wallet, an account or a key. Migration 039 adds an index for the
list of refunds and nothing else.
**Two faults found on the way, both fixed.** A refund asked with an `Idempotency-Key` that had already been used for the same refund of
*another* payment was answered with that other refund, and nothing was refunded: a key now stands for the address as well as the body. And the
web proxy's logs held customers' payment links: the access log in the answer after each payment, the log of errors whenever the API could not
be reached. Neither holds one now, nor what a merchant searched for; logs written before should be deleted.
**Known limits:** the gateway does not keep whether a person on the page or the merchant's server made a refund, answered a dispute or
changed a wallet. A payment begun before a wallet is withdrawn is still paid out to it; one meant for a withdrawn bank account or UPI address
waits for staff instead. A payment in crypto cannot be refunded. The balance and the statement read the merchant's whole history each time.
The list of disputes ends at the newest 200. An answer to a dispute that was not sent is lost at sign-out.

**Built (fifth part, 6e, 2026-12-28): the whole way of a new merchant, checked on every push.** CI opens the merchant's page in a real
browser and uses it as a merchant does, with answers that get lost or come too late, and measures this page, the reviewers' console and the
customers' pages at three widths, in light and dark colours. That found long names, labels and badges that ran over the edge of a phone,
which are fixed. A new merchant is taken on twice on every push: once in three browsers, one each for staff, the merchant and its customer,
and once from outside through the HTTPS proxy on the container stack (`deploy/onboarding-test.py`), from the sign-in link to the first
payment. No setting is edited and nothing restarts, the database is then backed up and restored, and on a gateway that runs on the restored
copy the merchant still signs in with its password and authenticator app, finds its payment and uses its API key.
**Known limits:** the console is used in a browser for taking on a merchant and measured everywhere, but its other decisions are not clicked
through in CI. Only Chrome is tried, not Safari or Firefox.

**For the lawyer** (A7, and question 18 on the verification company): what checks the RBI's rules for payment aggregators and its
KYC rules ask for on a merchant (which documents, which owners and signatories, whether the address must be visited, lighter checks
for small merchants, how often to repeat them); how long the records are kept and what the Digital Personal Data Protection Act
asks of us; whether a suspended merchant's money may be held; whether approving a merchant needs two people. The starting point is
the RBI's [Master Direction on Regulation of Payment Aggregators of 15 September 2025](https://rbi.org.in/Scripts/BS_ViewMasDirections.aspx?id=12896),
found by a web search and not checked by us. From 6b: what must be done, and who must be told, if a merchant's sign-in or API key is
stolen; and how long the log of a merchant's sign-ins may be kept (it holds the merchant's ID and the times, no addresses). From 6c: whether
a clean answer may verify a business without a person; what to do, and whom to tell, when a business or its owner is on a sanctions list,
and what the merchant may then be told; what follows for a merchant's money when an approval is taken back; and when a business must be
checked again (after some time, after a new name, after a change of owners). From 6d: whether and when a merchant must be paid what it won
back in a dispute after we had taken it out of a payout; whether changing where money goes needs a new code or a second person; and whether
the gateway must keep which person made a refund or answered a dispute.

**M6 is built.** **Next:** M7, the startup readiness pack.

### M8: customers pay in stablecoins (started 2026-12-01)

**WORKING ASSUMPTIONS**, for the lawyer and the accountant to confirm or replace. Everything below is simulated: there is no
real network, custody partner or customer, and we never hold the crypto ourselves.

**How a payment works**

1. The merchant asks for a price in rupees and says which stablecoin the customer pays in (USDC or USDT on Ethereum or
   Polygon, USDC or USDT on Solana, USDT on Tron; `Gateway:CryptoPayments:AcceptedAssets`).
2. The gateway prices it: the price in that stablecoin at the market rate, rounded up so the merchant is never short a
   fraction. There is no spread on this leg (assumption: the spread belongs to a conversion, and a stablecoin paid for a
   stablecoin has none; it comes back in M9, where the stablecoin is sold for rupees).
3. The customer is given an address for that payment alone, the exact amount to send, and a time to send it (30 minutes,
   `PaymentWindowMinutes`). The customer is screened first, so no address is given for a payment that could not complete.
4. The gateway watches the address. **The first transfer seen decides the payment**, once it is buried deep enough (the
   same depths as other sends: 12 blocks on Ethereum, 1 on Solana, 20 on Tron, 64 on Polygon in the sandbox):
   exactly the amount, first seen in time, is accepted; any other amount, or one first seen after the deadline, is
   **refunded to the paying wallet**, less what the network charges to send it back. A deposit that was seen in time is
   honoured even if the gateway noticed it late. A deposit to an expired payment is still looked for (72 hours,
   `LateDepositWatchHours`), to be refunded.
5. The paying wallet is screened once the deposit is confirmed, with the customer's limits (which count everything the
   customer pays, by card or in crypto). A risky wallet, a screening outage or a large payment waits for a person; a blocked
   one is rejected and its crypto frozen and reported, exactly as for a rejected card payment.
6. An accepted payment pays the merchant **in the same stablecoin, on the same network, to the merchant's active settlement
   wallet** (registered, screened and cooled off as before): what the customer paid, less the service fee, the GST on the
   fee and the network fee. The figures always add up exactly.

**The books** (all in the stablecoin; the network fee's cost is in the network's own coin): a confirmed deposit is booked as
**funds held for customers** (it is not ours), whatever is decided about the payment. Paying the merchant moves the fee to
`revenue:service_fees`, the GST to `liabilities:gst_payable`, the fee recovered to `revenue:network_fee_recovery` and the rest
to the merchant's wallet; a refund gives the deposit back, less the fee kept. After either, the funds held for the payment
are zero.

**Built so far**

- *Slice 1, the domain:* the pricing (`CryptoPaymentQuoteCalculator`), the payment and its legal moves
  (`CryptoPaymentOrder`), and the three ledger entries (`CryptoPaymentPostings`).
- *Slice 2, the service, in memory:* `CryptoPaymentService` creates a payment (customer screened first, merchant wallet
  checked, quote, deposit address) and advances it step by step under a per-payment lock: find the deposit, count
  confirmations, screen the paying wallet, pay the merchant, refund. Every step re-reads the payment, calls an idempotent
  provider and saves the state change with its ledger entry, so running it again is always safe; a sweep resumes every
  payment that stopped. A simulated chain (`SandboxChain`) and custody partner (`SandboxCryptoPaymentProvider`) stand in
  for the network: a test sends a transfer to the deposit address and "mines" blocks. The customer's limits now add up
  everything the customer pays, by card or in crypto, and the wording of a refusal before payment is shared by both
  flows. The service is not wired into the running API yet; that comes with the storage and the API.

- *Slice 3, PostgreSQL:* payments in crypto are kept in their own tables (migration 017), with the same guarantees as
  orders: a state machine the database enforces, append-only history, one transaction for a step and its ledger entry, a
  version check so a stale copy is refused, and a lock that holds across instances. A deposit address belongs to one
  payment and a transaction can pay only one payment. The ledger's entries now belong to an order or to a crypto payment.
  Still not wired into the running API.

- *Slice 4, the merchant API:* `POST /v1/crypto-payments` (one payment per `Idempotency-Key`), `GET /v1/crypto-payments/{id}`
  and its ledger, and the list of accepted assets. A merchant sees the same neutral view as for orders: review, rejection and
  freezing all show as `OnHold`, its events are numbered on their own, and every status change is posted to its webhook,
  signed, in order, and saved in the same transaction as the change. Why a deposit was refunded (the wrong amount, too late)
  is shown. Sandbox endpoints simulate the customer's transfer and the blocks that confirm it. The background worker moves
  payments on without anyone asking.

- *Slice 5, the customer's page:* a payment in crypto has a hosted page of its own (`/pay/<link>`, the `checkoutUrl` the
  merchant is given), built like the page for cards and UPI (one document, nothing loaded from another site, the same
  headers, no cookie, the signed link as the only credential; the link is signed for this purpose alone, so it never opens
  an order and an order's link never opens a payment). It shows what to send (the exact amount, the network, the address,
  with buttons that copy them), the time left and two warnings; then the confirmations as they build; then the result. A
  customer sees one of: waiting for the transfer, waiting for the network, payment received, expired, refund started,
  refunded. Review, rejection, freezing, settlement and failures all look like "payment received". A refund says why only
  when the customer's own transfer is the reason (the wrong amount, too late), and says what was sent back and what was kept
  for the network; a refund after a hold gives no reason. In the sandbox a form sends from a made-up test wallet (the exact
  amount, the exact amount not yet confirmed, or too little) and a button adds the confirming blocks.

- *Slice 6a, the reviewer's service and API:* `CryptoPaymentReviewService` gives the compliance officer the same work list
  and decisions as for orders: the payments held for a person or rejected (longest-waiting first, flagged after the review
  time limit, 24 hours), the frozen ones (no time limit), one payment in full (its real status, every step, the paying wallet,
  every screening decision and review action), and approve, reject, freeze and report, and release for refund. A decision is
  taken under the payment's lock, needs a reason (and, to freeze, the reference of the report filed), is saved with who made
  it and why, and then moves the payment on in the same call: an approval pays the merchant, a release sends the crypto
  back to the paying wallet less the network fee. A decision that does not fit the payment's state is refused and leaves no
  trace. The merchant sees only what it always sees: a hold, then a payout or a refund.

- *Slice 6b, the console:* the compliance console lists payments in crypto among the held and the frozen ones (a badge says
  "In crypto"; the paying wallet and the screening reasons are shown), longest-waiting first with the orders paid by card or
  UPI, and decides them through the routes above, with the same reason form. Each shows its own record on request.

- *Slice 6c, alerts:* the alert check now also looks at payments in crypto (`CryptoPaymentAlertChecks`, added to the gateway's
  own checks): a payment held for a person after 18 hours, and urgent past the 24-hour limit; a payment the gateway's own
  sweep cannot move on for 30 minutes (the crypto was received but cannot be screened, the payment was approved but the
  merchant has not been paid, a refund has not gone out), which is urgent because a customer's money is involved; a refund
  worth no more than the network's charge to send it, which stays unsent until a person decides (a warning); and a transfer,
  or the payout to the merchant, that still lacks its blocks two hours after (a warning). Texts name a payment by its first
  eight characters and the merchant, never the customer, a wallet or an address. At most 200 of a kind are named, longest
  waiting first.
  *Open, for the accountant:* what is to be done with a refund too small to send. Until that is decided and a way to resolve
  it exists, such a payment is reminded about every 12 hours like any open problem.

- *Slice 6d, reconciliation:* the daily reconciliation now also compares the custody partner's report with the books
  (`SandboxCustodyReport`), for both ways of paying: the crypto sent to merchants for orders paid by card or UPI, and for
  payments in crypto every transfer that reached a deposit address the partner handed out (not only the one that decided a
  payment), the payouts to merchants and the refunds, matched to the books' `CRYPTO_RECEIVED`, `CRYPTO_SENT` and
  `CRYPTO_REFUNDED` entries by transaction hash. A stray transfer to a deposit address (a second transfer, another coin) shows
  as money the provider reports that the books do not have; so does a deposit still waiting for confirmations, until it is
  booked on the next run. The alert check already reports a difference of that kind as urgent. In the sandbox the report is
  made from what the simulated network did, so it forgets everything when the gateway restarts.

**M8 is now complete in the sandbox.** What is still open in it: one transfer decides a payment and the amount must be
exact; a chain reorganisation is not handled; the Travel Rule data is not collected; there are no per-merchant limits for
payments in crypto; a refund too small to send has no way to be resolved; and the books need the month-end report, credit
notes, the TDS line and the conversion-rate record (the accountant's items, below).

**For the lawyer:** the customer-facing wording for refunds of crypto (that the network fee is kept, that a late or wrong
transfer is returned rather than completed, and that a deposit seen in time is honoured even if noticed late) and the
warning "send only that coin on that network".

**Known limits, kept visible:** one deposit decides a payment, and a second transfer to the address is not matched to
anything; the amount must be exact (no tolerance for a fee taken by the customer's wallet); a chain reorganisation is not
handled; the data the Travel Rule asks for is not collected; the GST is worked out on the stablecoin amount, and the
accountant converts it to rupees from the rate and the time kept with the quote.

### M9: merchants settled in rupees (crypto to fiat)

**The flow.** The customer pays in a stablecoin exactly as in M8 (deposit address, exact amount, confirmations, wallet
screening, refund of a wrong or late transfer). What changes is how the merchant is paid. Instead of the stablecoin going to
the merchant's wallet, the payment is **sold** for rupees on a simulated exchange, and the rupees are **paid out** to the
merchant's registered bank account or UPI address over a simulated payout network. A payout that fails is tried again; the
merchant is owed the rupees until the network confirms them.

**Slices.** (1) the domain: the quote, the payment's states and the books; (2) the merchant's payout destination, verified and
cooled off like a settlement wallet; (3) the simulated exchange and payout network and the steps that drive a payment through
them; (4) PostgreSQL storage; (5) the merchant API and webhooks, and the customer's page; (6) the reviewer console, alerts and
the reconciliation of the payout network. Each slice is built, tested and broken on purpose before the next.

**Working assumptions** (mine, until your lawyer and accountant answer in writing; none is advice, and each is a setting):

- The price is in rupees. The merchant's share is **fixed in the quote**, from the price: the spread, the service fee, the GST
  on the fee and the payout network's charge are taken from it, each rounded up so the gateway is never short a paisa, and the
  five figures add up to the price exactly. What the exchange actually pays does not change what the merchant is owed: the
  difference is the gateway's, booked as a gain or a loss on the exchange.
- The spread is 0.5% (50 basis points), taken once, on the sale of the stablecoin, and it is its own setting, not the spread
  used when rupees are turned into crypto. The fee and the GST on it are the same as in M8, in rupees.
- The payout goes over the first network, in the order configured, whose limits hold what the merchant would be left with
  after that network's own charge. **The limits and charges are placeholders, not the banks' rules:** UPI up to ₹1,00,000
  (no charge), IMPS up to ₹5,00,000, RTGS from ₹2,00,000, NEFT at any amount. They have to come from the partner bank before
  they mean anything.
- In the sandbox only test bank accounts and test UPI addresses are accepted, like test cards.
- TDS under section 194S on the sale, and GST on the spread, are **questions for the accountant** (compliance backlog B5 and
  B10); the books show the sale as its own entry so a line can be added, and none is added now.

**Slice 1 (built 2026-12-01), the domain.**

- *The quote.* A quote can say the merchant is paid in rupees (`RupeeSettlementPolicy`: the currency, the spread and the
  payout networks in order). It returns `RupeeTerms`: the spread, the fee, the GST, the payout charge, the amount the merchant
  receives and the network chosen. It is refused, with a reason, when the price is in another currency, when the spread and
  fees leave nothing, or when no network can take the amount that is left.
- *The payment.* The same payment record serves both ways of paying the merchant. After approval, a payment settled in
  rupees goes `ReadyToSettle` → `Sold` → `PayoutInitiated` → `Completed`, and a payout that fails goes `PayoutFailed` and is
  tried again. A person can give a payment up (`Failed`) after the sale or after a failed payout, never while a payout is
  still unconfirmed, because the money may already be on its way. A rupee payment names a payout destination and has no
  wallet; a stablecoin payment is the other way round; the two kinds of step never mix. The sale must be of everything the
  customer paid, for rupees; the payout must be exactly what the merchant is owed, over the network the quote chose, and a
  confirmation must be for the payout that was sent.
- *The books.* Two entries: **sold** (the customer's stablecoin leaves what is held for customers and the custodian's wallet;
  the rupees the exchange paid are held for the gateway, and from them the merchant's share becomes payable to the merchant and
  the rest is the fee, the GST owed to the tax authority, the spread and the charge billed for the payout, with the exchange's
  gain or loss) and **paid out** (what was owed to the merchant is paid out of the rupees held; what the network charged is an
  expense). After both, nothing is owed to the merchant and nothing is held for the customer.
- *The customer sees nothing new:* the sale and the payout look like any received payment. A merchant sees `Sold`,
  `PayoutInitiated`, `PayoutFailed` and `Completed` with their own numbering, like the other statuses.
- *Database:* migration 018 adds the three states and their moves to the state machine the database enforces. Storing a
  payment settled in rupees came with slice 4 (migration 020).

**Slice 2, part a (built 2026-12-01), where a merchant is paid: the rules and the service, in memory.** A merchant registers
a bank account (the account number and the IFSC code) or a UPI address, built on the same ideas as settlement wallets:

- *The partner holds the details; we keep a reference.* The account is checked with the payout partner
  (`IBeneficiaryDirectory`), which confirms it exists and is open and says whose it is. The gateway keeps the partner's
  reference and a masked form (`Test Bank XXXX0001`, `t***@testbank`), never the account number. The masked form is shown to
  the merchant, in webhooks and in logs; a partner that sent back anything with more than four digits in a row would be
  refused, so a mistake there cannot put a whole number in a webhook or the console. The name the bank holds on the account
  is kept for reviewers only.
- *Whose account it is.* The name on the account is compared with the merchant's name (`NameMatcher`: the same words in any
  order, ignoring "Private Limited" and the like, an initial matching a word that starts with it). An account in the
  merchant's own name, with a clean screening by the partner, is approved at once. One in a name that is only similar or
  different, or whose holder looks risky, waits for a reviewer; one whose holder is on a sanctions list can never be approved.
  An account that does not exist or is closed is refused, and so is anything when the partner cannot be reached: nothing is
  registered then.
- *Cooling-off.* An approved destination can be paid into only after 24 hours (`Gateway:Payouts:CoolingOffHours`, 0 to 720),
  so a merchant can spot and disable one it did not add, for example with a stolen API key. Each kind (a bank account, a UPI
  address) has one destination in use at a time, so a payment can go by UPI when it is small and by bank transfer when it is
  large; a replacement takes over from the one in use the moment it becomes usable, and only one change of each kind can be
  waiting. The merchant is told about every change by webhook (`payout_destination.status_changed`), in its own terms only.
- *Test accounts only, in the sandbox.* The simulated partner accepts the published test accounts (below) and refuses anything
  else, even a real account number, before it goes anywhere. The first test account is in the merchant's own name for any
  merchant; the others give each outcome.

| Account (IFSC `TEST0000001`) | UPI address | The partner says |
|---|---|---|
| `100000000001`, `100000000007` | `test.merchant@testbank`, `test.merchant2@testbank` | In the merchant's own name: approved. |
| `100000000002` | `partial.match@testbank` | In the merchant's name with more words: a reviewer decides. |
| `100000000003` | `third.party@testbank` | Another business: a reviewer decides. |
| `100000000004` | `blocked.holder@testbank` | The holder is on a sanctions list: never approved. |
| `100000000005` | `closed.account@testbank` | Closed: refused. |
| `100000000006` | `outage.partner@testbank` | The partner does not answer: refused, try again later. |
| `100000000008` | `returned.payout@testbank` | In the merchant's own name, but its bank returns every payout sent to it. |
| `100000000009` | `flaky.payout@testbank` | In the merchant's own name; the first payout to it times out and the second goes through. |

**Slice 2, part b (built 2026-12-02), storage and the merchant API.**

- *PostgreSQL* (migration 019): the destinations and their history, with the same guarantees as settlement wallets: the
  history cannot be changed, only a destination's status and retirement can change, a closed destination stays closed, an
  approved one can only be disabled, a destination whose holder is blocked can never be approved, a reviewer's decision always
  has a reason, and a change and its webhook notification are saved in one transaction. The database also refuses a masked form
  with more than four digits in a row, so a whole account number can never be stored there by mistake; a test looks for the
  account number in the tables and in the queued webhooks, and finds it nowhere.
- *The merchant API:* `GET` and `POST /v1/payout-destinations` and `POST /v1/payout-destinations/{id}/disable`: the masked form
  and a neutral status come back, never the name on the account or anything about the check. The merchant's name for the
  comparison is the `DisplayName` of its API client (or its client ID). When the partner cannot be reached the answer is `503`
  with `Retry-After`, because nothing is wrong with the request.
- *Webhooks:* `payout_destination.status_changed`, signed and delivered like the other notifications.

**Slice 2, part c (built 2026-12-02), the reviewer's side.**

- *The reviewer's API:* `GET /v1/review/payout-destinations` (the ones waiting, oldest first), `GET .../{id}` (one, in any state),
  `GET .../{id}/webhooks` (the merchant notifications about it, with their delivery state) and `POST .../{id}/approve`,
  `/reject` and `/disable`, each with a reason. The record shows the merchant's own name beside the name the bank holds on the
  account, how they compare (matched, similar or different), the partner's screening of the holder, the partner's reference,
  what the merchant sees, and the whole history; it never shows an account number. An approval of a holder on a sanctions list
  is refused, as for wallets.
- *The console:* a "Payout accounts to review" tile and section, built like the wallets one: each waiting account with the two
  names to compare, badges for the name comparison and the screening, and Approve and Reject (a sanctioned holder can only be
  rejected). The "Failed notifications" list now says what each is about (an order, a payment, a wallet or a payout account).
  Checked in a real browser: the tile and the list, the decisions with a reason, what the merchant sees afterwards, that an
  account in the merchant's own name is never listed, and a phone-width screen in dark mode without sideways scrolling.
- *Alerts:* a destination waiting for review longer than `Gateway:Alerts:ReviewWarnAfterHours` (18) is a warning, like a new
  wallet. The text carries the kind, the merchant and the hours, and nothing from the bank.

**Slice 2 is complete in the sandbox:** a merchant can register where it is paid in rupees, the account is checked and compared
by name, a person decides the doubtful ones, and every change is notified to the merchant. What it still cannot do is be paid:
the exchange, the payout network and the steps that use them are slice 3.

**Slice 3, part a (built 2026-12-02), the exchange and the payout network, simulated.**

- *Two ports.* An exchange (`IExchangeProvider`) sells the stablecoin a customer paid and returns the sale: what was sold, the
  rupees received, the rate and the exchange's own reference. A payout network (`IPayoutNetwork`) sends rupees to a
  beneficiary the payout partner holds, named by its reference and never by account details, over a chosen network, returns its
  own reference and what it charged, and later says whether the payout is pending, completed or failed, with a code. Both can
  be asked again safely: there is one sale for a payment and one payout for a payment and attempt, so a retry after a crash
  cannot sell or pay twice.
- *The simulated exchange.* It pays the sandbox market rate less 0.1% (10 basis points), so a sale comes out a little short of
  what the quote assumed, as real ones often do; the books show the difference as a loss on the exchange. It uses the rate route
  the quotes use, so a sale at a price the quote was made from comes out exactly, not a paisa short from a rate that cannot be
  written in decimals.
- *The simulated payout network.* It takes each network's own time, by the gateway's clock (UPI at once, IMPS one minute, RTGS
  five minutes, NEFT half an hour), and charges what the default settings assume (UPI nothing, IMPS ₹5, RTGS ₹25, NEFT ₹2). It
  pays only a beneficiary the simulated partner has checked, only over a network that fits it (UPI to a UPI address, the others
  to a bank account) and only in rupees. Two test accounts of each kind (table above) fail on purpose: one whose bank returns
  every payout, and one whose first payout times out and whose second goes through. Asked again for the same attempt, it
  answers with the payout it took first and names the account that one goes to. It forgets everything when the gateway
  restarts, like the other simulated partners, so a payout that was in flight then can no longer be followed.
- *Settings* (`Gateway:RupeeSettlement`, checked when the API starts): `SpreadBasisPoints` (50), `Rails` (the networks in the
  order they are tried, each as `Rail:minimum-maximum:charge` in rupees, for example `Upi:1-100000:0, Imps:1-500000:5`; the
  default is the one in the working assumptions above), `PayoutRetryMinutes` (15) and `MaximumPayoutAttempts` (5, counting the
  first). A mistyped network, an amount with more than two decimals or limits no bank has stop the start-up. **The limits and
  charges stay placeholders** (compliance backlog A9).
- *What a failure is called.* A network's own failure code becomes one of four reasons in a payment's history, which say what
  to do and nothing about the gateway's partners: `PAYOUT_DESTINATION_REJECTED` (the account returned it or does not exist),
  `PAYOUT_NETWORK_UNAVAILABLE`, `PAYOUT_LIMIT_EXCEEDED` and `PAYOUT_FAILED`.

**Slice 3, part b (built 2026-12-02), the payment flow to the bank.** The payment service now takes a payment paid out in rupees
from start to end (in memory here; slice 4 stores it in PostgreSQL):

- *Asking for rupees.* A payment asks for them with `SettleIn = "INR"` (any case); left out, the merchant is paid in the stablecoin
  as before, and anything else is refused (`UNSUPPORTED_SETTLEMENT`). The price must then be in rupees. The merchant needs a bank
  account or UPI address in use, not a settlement wallet (`NO_PAYOUT_DESTINATION` otherwise).
- *Which network, and which account.* Only the networks that reach a destination the merchant has in use are offered to the quote
  (UPI needs a UPI address, the others a bank account), in the configured order; the first whose limits hold what the merchant is
  left with is chosen, and the payment is created for the destination that network pays into. With the default settings a ₹10,000
  payment goes by UPI when the merchant has a UPI address (₹9,773 to the merchant) and by IMPS when it has only a bank account
  (₹9,768); ₹2,00,000 goes by IMPS (₹1,95,455). When no network can take the amount, nothing is created
  (`PAYOUT_AMOUNT_NOT_SUPPORTED`).
- *Screening.* The customer is screened before being given an address to pay, exactly as for any payment in crypto, except that
  there is no merchant wallet to screen: the bank account or UPI address was checked by the payout partner when it was registered.
  The decision says so (`no-wallet-involved`). The paying wallet is screened once the deposit is confirmed, as before, and a payment
  held for a person is sold only after a reviewer approves it. No network fee is quoted or recovered: nothing is sent on the chain to
  the merchant.
- *The steps.* Once approved, the stablecoin is sold (booked as `CRYPTO_SOLD`), then the merchant's share, fixed in the quote, is
  sent over the chosen network to the destination's partner reference, and the network is asked until it confirms the payout
  (booked as `RUPEE_PAYOUT`, with the network's own time and charge). Over UPI this all happens in one pass; IMPS takes a minute,
  RTGS five and NEFT half an hour in the sandbox. What the network charged is booked as the expense, and what the quote recovered
  from the merchant as revenue, so a difference between the two shows.
- *Retries.* A payout that fails because the network was unavailable, or for a reason the network did not explain, is sent again
  15 minutes after the failure (`PayoutRetryMinutes`), up to 5 attempts in all (`MaximumPayoutAttempts`). One the merchant's bank
  sent back (`PAYOUT_DESTINATION_REJECTED`) or one over a network's limit is **not** sent again on its own: a person decides
  (compliance backlog A11). The merchant sees each failure and its reason, and the books keep the rupees owed to it until a payout
  is confirmed. Every send carries its attempt number, so asking again after a crash returns the payout already sent.
- *A lost answer* (2026-12-23). The network can take a payout while its answer never arrives. Nothing is recorded then, and the
  next send carries the same attempt number, so the network answers with the payout it already took instead of paying twice, even
  if the payout is sent to another account by then. Its answer names the account that payout goes to, and that is the account the
  gateway records, not the one it has just asked for. The payment moves to that account, so a later payout goes there too, unless
  the merchant has withdrawn it since. An account that is not one of the merchant's is never recorded (`PAYOUT_MISMATCH`): the log,
  or the answer to the reviewer, gives the network's reference, to ask the payout partner about.
- *A withdrawn account is never paid into.* The payout goes to the account the payment was created for, as long as it is still
  approved. One the merchant or a reviewer has withdrawn since is not paid, even if another account is now in use: the payment
  waits, sold, for a person. One the merchant has replaced is still its own checked account, so a payment already on its way is
  completed there. A payout the network took before the account was withdrawn cannot be called back. If its answer was lost, the
  gateway does not know about it and no longer asks: it is found when a person sends the payout to another account. The daily
  reconciliation reports it once it has gone through (`MISSING_IN_LEDGER`, an urgent alert).
- *Outages.* When the exchange, the payout network or its status cannot be reached, the payment stays where it was and the next
  sweep carries on; nothing is sold, sent or booked twice, even when the gateway is asked to process the same payment many times
  at once.

**Slice 4 (built 2026-12-02), storage in PostgreSQL** (migration 020). A payment paid in rupees is stored and read back like
any payment in crypto, so it survives a restart and works with several API instances:

- *Its own figures.* Each way of paying the merchant has its own rule, which the database checks: in the stablecoin, the
  customer's coins make up the fee, the GST, the network fee and the merchant's share, as before; in rupees, the spread, the fee,
  the GST, the payout network's charge and the merchant's share make up the price, the price is in rupees, there is no wallet
  and no network fee, and the payment names its payout network and the account it is paid into.
- *Only the merchant's own account.* A payment names the destination together with its merchant, so the database refuses a
  payment pointing at another merchant's bank account, whatever the code does.
- *The quote never changes.* Once stored, no part of a payment's quote (the price, the figures, the network, the account, the
  prices it was made from, the time to pay) can be changed, by the gateway or by anyone else with access to the database; each of
  its 24 parts was tried on its own. A sale, once recorded, cannot change either.
- *The sale and every payout.* The sale is kept with the exchange's reference, what it brought in and the rate; one trade sells
  one payment only, and nothing is paid out before the sale. Every payout sent is kept in order, the failed ones too, with the
  network's own reference and times, so each can be checked against the network's records. Each must be exactly the merchant's
  share over the network the quote chose; only the latest can be confirmed, once; a payment is paid out at most once; and nothing
  about a payout can be edited or deleted.
- *The sweep* looks at sold payments and at payouts on their way or failed, as the in-memory one does.
- *Checked on a real database:* a payment read back by a second instance at each step is identical; a retried payout keeps both
  attempts; a payout the bank sent back still leaves the merchant owed after a reload; two instances racing on one payment sell and
  pay once; a payment whose stored payouts disagree with its history is refused rather than trusted; and the times of a payout
  network whose clock is a few seconds off are kept as the network gave them.
- *Still simulations:* the exchange and the payout network forget everything when the gateway restarts, so a payout in flight at
  that moment can no longer be followed; it waits (and slice 6 adds an alert for it).

**Slice 5 (built 2026-12-02), the merchant API, webhooks and the customer's page.**

- *Asking for rupees:* `POST /v1/crypto-payments` takes `"settleIn": "INR"`. The answer's `terms` give the rupee split (`spread`,
  `serviceFee`, `gst`, `payoutFee`, `settlementAmount` in `INR`) and the `payoutNetwork`, with `payoutDestinationId`; there is no
  `networkFee`. A payment in the stablecoin answers as before, without these fields. The refusals from slice 3 come back as
  `422` with their codes, and the way the merchant is paid is part of what an `Idempotency-Key` stands for.
- *What the merchant sees of the payout:* `payout` gives the network, the amount, the masked destination, the network's own
  reference (a UTR, so the merchant can find it on its bank statement), how many times it was sent and when it was sent and
  confirmed. It never shows the account number, the name the bank holds, the exchange or the payout network the gateway uses,
  the sale or what the network charged the gateway.
- *Webhooks* need no change: `crypto_payment.status_changed` already follows every step a merchant sees, now including `Sold`,
  `PayoutInitiated`, `PayoutFailed` with its reason, and `Completed`. The bank reference stays out of notifications.
- *The customer's page* needs no change either: a customer sees "payment received" from the moment the deposit is confirmed, and
  nothing of how the merchant is paid (checked: no account, network, amount or reference on the page).
- *Reviewers* see a held payment paid in rupees in the queue and in full, and approving it sells and pays out at once. The
  console's own view of sales and payouts is slice 6.
- *Checked on a real database with the real API:* ₹10,000 paid out by UPI at once and ₹2,00,000 by IMPS a minute later by the
  background worker, with the rows, the books and the customer's page as expected; after a restart the stored payments read back
  unchanged, and a payout that was in flight is kept but can no longer be followed by the simulated network (it waits; slice 6
  alerts on it).
- *A decision for you:* the payment's ledger (`GET /v1/crypto-payments/{id}/ledger`) shows the books as kept, so for a payment
  paid in rupees a merchant also sees the gateway's spread and its gain or loss on the sale (and, as for every payment in crypto,
  the partners' names in the account codes). If merchants should see only their own lines, that is a small change.

**Slice 6a (built 2026-12-02), a person's decisions on payouts that wait for one** (migration 021).

- *The list:* `GET /v1/review/crypto-payments/payouts` shows the payouts the gateway will not send by itself, longest-waiting
  first: a sold payment whose bank account or UPI address was withdrawn (`DESTINATION_WITHDRAWN`), and a failed payout that
  waiting will not mend, such as one the bank sent back, or that has used all its attempts (`RETRIES_STOPPED`). A payout the
  gateway will still try again is not listed. Each shows the payment's destination and its status, and the merchant's
  destination of the same kind in use now.
- *Send it again* (`/retry-payout`): once more, to the same destination, now; for example after the merchant's bank has mended
  the account. Only after a failure, and only to a destination still approved (a replaced one counts; a withdrawn one does not).
- *Send it elsewhere* (`/redirect-payout`): to the merchant's destination in use now, of the kind the quoted network pays into (a
  bank account for IMPS, NEFT and RTGS, a UPI address for UPI). Never to an account still in its cooling-off period, which
  protects a merchant whose login was taken over; until the new account is in use, the old one is still "the one in use", and the
  request is refused as the same destination. The reviewer cannot pick an account; the merchant chooses where it is paid.
- *Recorded only once sent:* the decision is checked first, then the payout is sent, and only once the network has taken it are
  the decision (who, why, when) and the payout saved together. A decision that check refuses sends nothing. Two reviewers deciding
  at once send the payout once.
- *When the network does not answer* (changed 2026-12-23), nothing is recorded and the reviewer is told to try again (`503`). The
  network may have taken the payout all the same, so nobody is told that nothing was sent; the next send finds it. If that payout
  goes to another account than the reviewer now decided on, it is recorded for its own account and followed, and the decision is
  refused and not recorded, because it was not carried out (`PAYOUT_ALREADY_SENT`). Should the bank send that payout back, the
  reviewer can decide again. Who made a decision that got no answer is only in the log, also when the reviewer closed the page
  before the answer came.
- *In the database:* the two decisions are review actions like the others. Where a payment is paid out may now change, by a
  redirect or by a payout found on its way to another account, but only from a sold payment or a failed payout, and only to an
  approved destination of the same merchant and of the same kind; the rest of the quote and the sale stay fixed.
- *What the reviewer sees:* a payment's full view now shows the sale (exchange, reference, what was sold, what it brought in, the
  rate) and every payout sent, failed ones included, with the payout network and what it charged the gateway. The merchant's view
  is unchanged: it shows the latest payout and how many times it was sent.

**Slice 6b (built 2026-12-02), the console.** The reviewer console has a "Payouts waiting" tile and section: each payout says why
it waits (in words: "the bank sent it back", "sold, no payout on record"), how often it was sent, the payment's account and its
state, and the account the merchant has in use now, all masked. Only the decisions that can be taken are offered: "Send again" after
a failure to an account still the merchant's, "Send to the account in use" when there is another; a sold payment whose account was
withdrawn and that has no other offers nothing, and says the merchant has to add one. Each asks for a reason. A payment's record
now also shows the sale (exchange, reference, what was sold, what it brought in, the rate) and every payout sent, with the
partner's reference and what the network charged. Checked in a real browser against the real API on a real database: a UPI payout
the bank sent back, sent to the merchant's new address and paid at once; a sold payment whose account was withdrawn, offered
nothing until the merchant added a bank account, then sent there by IMPS and confirmed by the background worker a minute later;
and the same list on a phone in dark mode.

**Slice 6c (built 2026-12-02), alerts.** The alert check (and the console's open problems) now covers payouts of rupees:

- *Waiting for a person:* a warning at once, since nobody else will decide it, and urgent once it has waited past the review
  limit (24 hours). The text says why: the bank sent it back, a limit, the number of times it failed, or that the merchant
  withdrew the account it was for, and whether the merchant has another in use (if not, the merchant has to add one first).
- *Cannot be sent:* urgent when a sold payment has not been paid out within 30 minutes, or a failed payout has not been sent
  again 30 minutes after its retry was due. This closes a gap: a send the payout network does not answer uses up no attempt, so
  such a payout would otherwise never come to a person. The text says that the network has not confirmed a payout, and not that
  nothing was sent: it may have taken one, and a merchant who is then paid by hand is paid twice.
- *Never confirmed:* a warning when the network has not confirmed a payout 2 hours after it was sent
  (`Gateway:Alerts:RupeePayoutUnconfirmedAfterMinutes`): it may be lost, or no longer followed (the simulated network forgets
  payouts when the gateway restarts). The person checks it with the payout partner by its reference.
- Texts name the payment by its first eight characters and the merchant by ID: no customer, account or reference.

**Slice 6d (built 2026-12-02), reconciliation.** The daily reconciliation now also compares the exchange's report (each sale,
by its reference, with what it paid in rupees) and the payout network's report (each payout that went through, by its UTR, at
the network's own time) with the books. A payout still on its way, or one that failed or came back, moved no money for good and
is in neither. A sale the books do not have, or a payout the network made that the gateway has not yet seen go through, shows
as `MISSING_IN_LEDGER`; the second clears once the gateway catches up, since the payout is booked at the network's time, on the
right day, and the day before is checked again each morning. A payout whose answer was lost shows the same way until it is found; if
that takes more than two days, reconcile its day again to clear it. Checked through the real flow in memory and on a real database.
The network's charges to the gateway are not part of these reports yet: a real partner's statement lists them, and they would
be reconciled against the payout cost the books record.

**M9's planned slices are built, in the sandbox.** A merchant can ask to be paid in rupees; the customer pays in a stablecoin; the gateway sells
it and pays the merchant's bank account or UPI address, follows the payout, retries what waiting can mend, and hands the rest to
a person, who can send it again or to the merchant's account in use; alerts and the daily reconciliation cover each step.
Returning undelivered rupees to the customer is not built: see A11 in the compliance backlog. Everything here is simulated: no
exchange, payout partner or bank is connected, and none can be without the licensing answers in the compliance backlog.

## Beyond the sample: for your lawyer and accountant

These are questions to take to them, not advice and not decisions. None blocks the sample project. Several now have a
working position to design around (next section) until they answer in writing.

- **[Lawyer]** Whether collecting rupees from customers and settling merchants makes the company a *payment aggregator*
  that needs RBI authorisation, as opposed to a technology-only gateway; what capital, escrow or nodal-account
  rules would then apply.
- **[Lawyer]** How the company would reach UPI, cards and netbanking (usually through a sponsor bank or licensed
  provider), and what each agreement requires.
- **[Lawyer]** Merchant verification (KYB), anti-money-laundering duties and grievance handling that apply to a gateway,
  on top of the crypto-side points already listed.
- **[Lawyer]** Where payment data must be stored (see question 9), and chargeback and dispute rules.
- **[Lawyer]** PCI DSS: it applies to whoever stores, processes or transmits card data. Whether and at what level it
  would apply, and whether to avoid it by using a certified card-vaulting provider for real card data.
- **[Accountant]** GST on gateway fees; how customer money in transit differs from revenue in the books; the tax
  treatment of settling merchants in crypto, including any tax deducted at source on virtual digital asset transfers.

## Working assumptions (recorded 2026-11-28)

**WORKING ASSUMPTIONS pending written advice from an Indian fintech lawyer and a chartered accountant. Not legal or tax
advice.** The rules, figures and section numbers below are as you gave them. I have not checked them, and I am not
qualified to. Each one is a default to design and build against. Each has an owner and a status in
[compliance-backlog.md](compliance-backlog.md); **[Lawyer]** and **[Accountant]** mark who confirms it. The working
answers to questions 6, 17, 19, 22, 23, 25 and 27 are in [decisions.md](decisions.md).

### Legal position to design around

- **Payment aggregator activity.** Collecting rupees from customers and settling merchants is assumed to be payment
  aggregator (PA-O) activity under the RBI Directions 2025. Non-banks need authorisation, ₹15 crore net worth at
  application, and ₹25 crore by the end of year 3. **[Lawyer]** Confirm the category, the figures and the dates.
- **Preferred route to market.** Plug a real bank's or licensed payment aggregator's adapter into the existing rail port
  (`IPaymentRail`), so the licensed partner holds customer funds. **We do not hold customer money ourselves.**
- **If we ever hold funds ourselves**, these are needed before launch, each as a backlog item and not as code: an escrow
  account with a bank, merchant KYC/KYB, settlement timelines, a grievance officer, and incident reporting.
- **Data stays in India.** All payment data is kept in India. Card numbers, CVV and PINs are never stored; the existing
  design in which the gateway cannot store a card number stays.
- **PCI DSS.** Our own card fields count as handling card data. No real card is ever accepted until the card fields sit on
  an isolated, certified origin, or on a certified provider's hosted fields. This moved from "left out" to a **hard launch
  blocker**.
- **Privacy.** Users' data is treated as personal data under the DPDP Act. A privacy notice, a retention schedule and a
  deletion process are backlog items.
- **Customer wording.** "Nothing was charged" is said only where we know it is true. Otherwise the page says "we could not
  confirm a charge; if you were debited, it will be reversed by your bank".

### Crypto settlement (VDA) position

- **A VDA service provider.** Assume the company is a virtual digital asset service provider under India's
  anti-money-laundering law: register with FIU-IND, name a principal officer, and run KYC and a suspicious-transaction
  process. This is a **launch blocker for any real crypto settlement**. **[Lawyer]** Confirm, including whether it still
  applies when a licensed partner sends the crypto.
- **Tax deducted at source.** 1% TDS under section 194S may arise on the crypto leg. It is to be modelled as a
  configurable deduction line on the ledger, **off in sandbox**. **[Accountant]** Who deducts it in our flow: the gateway,
  a partner, the customer, or nobody?
- **Merchant tax.** Merchants bear 30% tax on VDA income, with no loss set-off. This goes in merchant documentation as
  information, not as advice. **[Accountant]** Confirm the wording.
- **Auditable conversion record.** Each conversion's rate and time is recorded and kept.

### Accounting treatment (default)

- **Customer money in transit is a liability** (client funds), never revenue. Our revenue is only the fee.
- **Customer funds are kept apart from our own** in the ledger, with an account for "payable to merchants" and one for
  "funds held for customers".
- **GST at 18% on our fees**, with the fee and the GST as separate lines on every settlement report and invoice. Interest
  or float income is treated as taxable service income, **to be confirmed**. **[Accountant]** Whether the GST is added on
  top of the fee (my default, so the merchant pays the fee plus GST) or included in it, whether it applies to the
  spread as well as the service fee (my default: the service fee only), and how it is rounded (my default: up to the
  smallest unit).
- **Refunds reverse the fee and its GST in the same period**, with a credit-note record.
- **Immutable records for at least 8 years** (the accountant to confirm).
- **A month-end reconciliation report** shows: customer funds in = merchant payable + fees + GST + refunds in flight.

Building these into the ledger is under way: the two customer-money accounts and the GST lines are built (2026-11-28); the
TDS line, credit notes and the month-end report follow. What is built and what is not is in the change log and in
[compliance-backlog.md](compliance-backlog.md).

## The five assumptions: confirmed (2026-11-28)

1. **Sandbox only: confirmed, and a hard rule.** No real card, UPI or bank money is accepted until (a) we hold RBI payment
   aggregator authorisation, or (b) a licensed payment aggregator or bank is the merchant of record and holds the money.
   The startup guard that refuses non-sandbox payment networks stays.
2. **The crypto side stays simulated: confirmed.** No real crypto transfer happens until the VDA/AML position above is
   signed off. Only the rupee collection is ours.
3. **Cards and UPI first: confirmed** (M1), because they are the most common in India and exercise the most (tokens, OTP,
   approval); netbanking and bank transfer follow in M5.
4. **The placeholder name** `gateway-processor` stays. No brand or domain is used publicly until question 22 is decided.
5. **The simulated partner provider stays**, selectable by setting (`Gateway:Fiat:Provider=SandboxPartner`), until you say
   to retire it.
