# Decisions

What has been decided for the crypto payment gateway, what is proposed, and what is still open.

- **ANSWERED**: you decided. Your own words are quoted where you gave them.
- **WORKING ASSUMPTION** (or **WORKING ANSWER**): you decided it on 2026-11-28 as a default to build against,
  **pending written advice from an Indian fintech lawyer and a chartered accountant**. It is not legal or tax advice, the
  rules and figures in it are as you gave them (I have not checked them), and it can change when they answer.
- **PROPOSED**: my suggested default and the reason for it. It applies until you change it.
- **OPEN**: needed from you.

**[Lawyer]** and **[Accountant]** mark points to take to your lawyer or accountant. Nothing in this
file is legal or tax advice.

Last updated: 2026-12-28.

## Still needed from you

- **Written advice** from an Indian fintech lawyer and a chartered accountant on every working assumption below, in
  [own-gateway.md](own-gateway.md) and in [compliance-backlog.md](compliance-backlog.md). Nothing marked WORKING is final
  until then.
- **Names for the owners** in the compliance backlog: the principal officer and the compliance officer (today that is you,
  question 6), the grievance officer, the out-of-hours alert owner and a second alert recipient (question 27), and the two
  holders of the backup key (question 23).
- Question 22: a brand name and domain, after a trademark search.
- Question 6: say when you want me to draft the AML/KYC policy from the RBI KYC Direction, for the lawyer to review.
- The points marked **[Lawyer]** and **[Accountant]**.

## ★ Working assumptions of 2026-11-28

You accepted milestone 1 and decided the following as **WORKING ASSUMPTIONS**, pending written advice from an Indian fintech
lawyer and a chartered accountant. Not legal or tax advice. The positions are written out in
[own-gateway.md](own-gateway.md); what stands between the sample and real money, with an owner for each item, is in
[compliance-backlog.md](compliance-backlog.md).

- **The five assumptions are confirmed.** Sandbox only, now a hard rule: no real card, UPI or bank money until we hold RBI
  payment aggregator authorisation, or a licensed payment aggregator or bank is the merchant of record and holds the money.
  The crypto side stays simulated until the VDA/AML position is signed off. Cards and UPI first. The placeholder name
  `gateway-processor`, with no brand or domain use before question 22. The partner simulator stays, selectable by setting,
  until you say to retire it. The startup guard that refuses non-sandbox rails stays, and no sandbox-only safeguard is
  removed.
- **Route to market.** A real bank or licensed payment aggregator plugs into the existing rail port and holds customer funds;
  we do not hold customer money. If we ever do, an escrow account with a bank, merchant KYC/KYB, settlement timelines, a
  grievance officer and incident reporting come first. Each is a backlog item, not code.
- **Card data.** Card numbers, CVV and PINs are never stored. No real card is accepted until the card fields sit on an
  isolated, certified origin or a certified provider's hosted fields: a hard launch blocker, moved from "left out".
- **Data.** Payment data stays in India. Users' data is personal data under the DPDP Act: a privacy notice, a retention
  schedule and a deletion process are backlog items.
- **Customer wording.** "Nothing was charged" only where we know it; otherwise "we could not confirm a charge; if you were
  debited, it will be reversed by your bank".
- **Crypto settlement.** Assume we are a VDA service provider under India's anti-money-laundering law (FIU-IND registration,
  a principal officer, KYC and a suspicious-transaction process): a launch blocker for any real crypto settlement. 1% TDS
  under section 194S may arise on the crypto leg: a configurable ledger line, off in sandbox. Merchants bear 30% tax on VDA
  income with no loss set-off, stated in merchant documentation as information, not advice. Each conversion's rate and time
  is kept.
- **Accounting.** Customer money in transit is a liability, never revenue; our revenue is only the fee. Customer funds are
  kept apart from our own ("payable to merchants", "funds held for customers"). GST at 18% on fees, as its own line on every
  settlement report and invoice; float income is taxable, to be confirmed. Refunds reverse the fee and its GST in the same
  period with a credit note (but see the M3 note of 2026-12-07 below: for a refund a merchant makes after it was paid, the
  gateway keeps its fee and the GST until the accountant decides). Records are kept immutable for at least 8 years. A month-end report shows customer funds in =
  merchant payable + fees + GST + refunds in flight.
- **Open items, working answers:** questions 6, 17, 19, 22, 23, 25 and 27 below.

## ★ Product scope

### 1. Which flows, in what order?
**ANSWERED**: "No just as a payment gateway but with crypto." A payment gateway for merchants, not a
consumer on-ramp.
- **ANSWERED** (2026-11-24): the customer can choose. Customers pay in INR or in stablecoins, and each
  merchant picks whether it is settled in INR or in stablecoins.
- **ANSWERED** (2026-12-01): "My Goal is to make a payment gateway for crypto to fiat and fiat to crypto like the visa,
  mastercard kind of things." The gateway works in both directions. I read "like Visa and Mastercard" as a service
  layer that takes a customer's payment in whatever form and settles the merchant in whatever form it chooses, over the
  existing money networks, and not as a new card network (Visa and Mastercard are licensed networks of banks). Say if you
  meant something else. The road to it is in [own-gateway.md](own-gateway.md).
- **ANSWERED** (2026-12-28): a wallet for people as well: somebody keeps money in one country and uses it in another, "one by one" for each
  country, with an app for phones, Linux and the web. The payment gateway goes on as it was and becomes the engine under it. What is
  built is in [wallet.md](wallet.md).
- **PROPOSED** build order: (1) customer pays INR, merchant receives stablecoins: built in the sandbox (M1, M2);
  (2) customer pays stablecoins, merchant receives stablecoins: milestone M8; (3) merchants settled in INR, which is
  crypto to fiat: milestone M9. Recommended next: M8 and M9, because without them only one direction of the goal exists.
- **[Lawyer]** INR in and INR out is ordinary payment aggregation (RBI rules), and paying a merchant INR for
  a customer's crypto is an off-ramp. Each may need its own licence or a licensed partner.

### 2. Who are the customers, and what is the interface?
**ANSWERED** (2026-11-24): merchants, through an API plus a checkout page that the gateway hosts. Their
customers pay on that page.
- Built: signed webhooks tell each merchant about every status change it may see, in order, with retries
  (compliance steps appear only as "on hold").
- Built: the hosted checkout page. Each order links to it; the customer sees the merchant, the amount and the
  deadline, picks a payment method and pays (simulated in the sandbox; the partner's payment step once one is
  chosen). Customers see only waiting, received, refund started, refunded or expired.
- **[Lawyer]** What the checkout page must show a customer (for example terms, privacy notice, refund policy and a
  grievance contact under the rules for payment aggregators and consumer protection), and what a customer may be
  told when a received payment is later refunded after a compliance hold.

- **WORKING ASSUMPTION** (2026-12-28): people are customers too, through the wallet. The first ones are visitors to India, who spend in
  rupees what they added from home. Crypto stays out of the wallet. Their interface is one app, made with Flutter, for Android, iPhone, Linux, the
  web, Windows and Mac.
- **[Lawyer]** What a person must be shown and must agree to before they put money into a wallet.

### 3. Operate as a regulated operator, or partner with licensed providers first?
**ANSWERED**: "Yes partners." Start by partnering with licensed providers.
- **Updated 2026-11-27:** for collecting rupees this is superseded: we build our own payment gateway as a sample
  project (question 11, [own-gateway.md](own-gateway.md)). It stays sandbox only, so no licence is needed for the
  sample. A real launch still needs licensed access to the real networks and the right authorisations, whoever writes
  the software.
- **WORKING ASSUMPTION** (2026-11-28): the preferred route to market is to plug a real bank's or licensed payment
  aggregator's adapter into the existing rail port, so the licensed partner holds customer funds and we do not. If we ever
  hold funds ourselves, an escrow account with a bank, merchant KYC/KYB, settlement timelines, a grievance officer and
  incident reporting are needed before launch ([compliance-backlog.md](compliance-backlog.md)).
- **WORKING ASSUMPTION** (2026-12-28), the same for the wallet: a company licensed to issue wallets issues it and holds people's money. We
  make the app and keep the balances and the books.
- **[Lawyer]** The points listed at the end of [own-gateway.md](own-gateway.md) and of [wallet.md](wallet.md#for-your-advisers-before-any-real-money).

### 4. Launch markets and currencies, and the payment partner and price source for each
**ANSWERED** (part): "India for now later all over the world"; currency "INR".
- Payment partner: see question 11.
- Price source: **PROPOSED**: the partner's quote. The partner fills the order, so its rate is the one
  that counts. The sandbox price feed stays for development and tests.

## ★ Legal and compliance (before any real money)

### 5. Where is the company incorporated, and where are the customers?
**ANSWERED**: customers in India now, worldwide later. The company is incorporated in India (2026-11-24).
- **WORKING ASSUMPTION** (2026-11-28): assume the company is a virtual digital asset (VDA) service provider under India's
  anti-money-laundering law: register with FIU-IND, name a principal officer, and run KYC and a suspicious-transaction
  process. This is a launch blocker for any real crypto settlement.
- **[Lawyer]** Which registrations your company needs (for example with FIU-IND under PMLA as a virtual
  digital asset service provider) depends on what your company itself does when a licensed partner
  handles the money and the crypto.

### 6. Who is the compliance officer (MLRO)? Is there an AML/KYC policy? Who reviews held orders, and how fast?
**ANSWERED** (2026-11-24): you act as the compliance officer for now and review held payments within 24 hours.
- Built: the review queue shows how long each held payment has waited and flags any older than 24 hours, and
  every decision is logged with your username and reason. The reviewer console at `/review` puts the queue, frozen
  payments and wallets waiting for review on one page.
- Built (2026-11-26): each reviewer has their own account and signs in with a password and an authenticator-app code;
  reviewer API keys are no longer accepted. Sign-ins and failed attempts are logged, and repeated failures pause
  sign-in. Set up your own account with the reviewer setup command (README, Reviewer accounts).
- Proposed: never share an account; give each new reviewer their own, so the log always shows who decided.
- **[Lawyer]** How long reviewer sign-in records and review decisions must be kept, and whether some decisions
  (for example releasing frozen money) need a second person's approval.
- **WORKING ANSWER** (2026-11-28): write a board-approved AML/KYC policy covering KYC, KYB, sanctions screening,
  monitoring, suspicious-transaction reporting and 5-year record keeping, drafted from the RBI KYC Direction for the
  lawyer to review. Not drafted yet: say when you want the first draft ([compliance-backlog.md](compliance-backlog.md)).
- **[Lawyer]** Whether your company must formally appoint officers (for example a principal officer and a
  designated director under PMLA) and what its written policy must cover.
- **[Lawyer]** How the 5-year period for AML records, the 8-year period for accounting records and the duty to delete
  personal data under the DPDP Act fit together.

### 7. What is the real sanctions and blocked-country list, and what happens to money from a rejected order?
**ANSWERED** (part): money from a rejected order is frozen and reported ("Freeze and report it").
- Built: a rejected payment's money moves to Frozen when you record the report reference; it can only be
  refunded through a later, reasoned release.
- **ANSWERED** (2026-11-24): Indian residents only. The gateway uses an allow-list containing only India and
  refuses everyone else. This replaces the placeholder blocked list (CU, IR, KP, SY).
- Built: the country rule is an allow-list containing only India by default. Configuration replaces it, for
  example `Gateway__Compliance__Countries=IN,AE`, or switches to a block-list.
- Individual sanctions screening of payers is done by the partner (questions 17 and 18).
- **[Lawyer]** Who files the report, and with whom, when the partner holds the money.

### 8. Travel Rule: which transfers, and which provider?
**ANSWERED** (2026-11-24): the partner handles Travel Rule data on the transfers it makes. Your own provider
can be added later.
- **[Lawyer]** Confirm that the partner's handling covers your obligations.

### 9. Data protection and residency
**ANSWERED** (2026-11-24): personal and payment data is stored in India only.
- When the gateway moves off your machine, its database and backups go in an Indian cloud region, and the
  partner must confirm it also keeps the data in India.
- **WORKING ASSUMPTION** (2026-11-28): users' data is personal data under the DPDP Act. A privacy notice, a retention
  schedule and a deletion process are backlog items ([compliance-backlog.md](compliance-backlog.md)). Card numbers, CVV and
  PINs are never stored.
- **[Lawyer]** India's DPDP Act, and any payment-data storage rules that apply to you or your partner.

## ★ Collecting fiat

### 10. Payment methods and local rails
**ANSWERED** (2026-11-24): INR by UPI, debit and credit cards, netbanking, and bank transfer
(IMPS, NEFT, RTGS).
- Cards can be charged back, so the card policy in question 11 applies.
- **PROPOSED**: bank transfers carry a unique payment reference so each transfer is matched to exactly one
  payment; transfers without a matching reference, or for the wrong amount, are refunded. Built (M5): the reference is an
  account number made for that one payment, so nothing depends on what the customer types. Money for an account that is
  none of ours, of the wrong amount, too late or sent a second time goes back to its sender.
- **PROPOSED** (2026-12-21, milestone M5): netbanking is built like UPI. The customer picks a bank on our checkout and
  approves the payment on that bank's own page, so we never see a bank login and keep only the bank's name. Disputes stay
  card-only; a netbanking payment is refunded back through the bank. In the sandbox only four test banks exist and the "bank's
  page" is two buttons. Built (M5, first part). How a real bank page is reached, and with which bank, is for the partner (A17).
- **Built** (2026-12-22, milestone M5): all four methods work end to end in the sandbox, on the working assumptions in
  [own-gateway.md](own-gateway.md). How real per-payment accounts work, and how a NEFT transfer fits the 15 minutes a
  customer has to pay, is for the partner bank (A17).

### 11. Payment partner, and a chargeback and fraud policy for cards
**ANSWERED** (2026-11-27): "we should be independent of that and create our very own payment gateway. For now scale
it as a sample project; we can scale it as a startup once we can complete the project." This replaces your earlier
"a payment provider" (2026-11-24). The plan, assumptions and milestones are in [own-gateway.md](own-gateway.md)
(**PROPOSED**); the card chargeback and fraud policy below becomes part of milestones M2 and M3.

The shortlist below is kept for reference, for the day a licensed partner is wanted for real money or for the crypto
side. Shortlist to contact. Each claim below comes from the provider's own or a comparison website and is
**unverified**. Nothing has been signed up for.

| Candidate | Why it is on the list (unverified) |
|---|---|
| OnMeta | API-first on-ramp and off-ramp; INR by UPI and bank transfer; says it has an FIU-registered entity. |
| Transak | Widget and API; lists UPI for India. |
| TransFi | Merchant checkout taking INR, cards and USDT through one integration. |
| Onramp Money (Buyhatke Internet Pvt Ltd) | Named as FIU-IND registered in comparisons; INR payouts by IMPS, NEFT and RTGS, but with a high minimum (reported 15,000 USDT) for some flows. |
| GSX Solutions | Listed in Circle's partner directory; says it is an FIU-registered INR settlement layer for stablecoins. |

Questions to put to each: proof of FIU-IND registration (check it against the government's published
list; a parliamentary answer reported 54 registered providers as of 9 March 2026); which INR methods
(UPI, cards, netbanking, bank transfer) and which coins and networks from question 13; whether they can
settle merchants in stablecoins and in INR; payer KYC, wallet screening and Travel Rule handling; data kept
in India; quote-lock length; minimum and maximum amounts; fees; and a test environment with API keys.
- Built: daily reconciliation against each provider's settlement report. The chosen partner must provide a
  daily report (by API or file) that lists each movement with the same IDs its webhooks use; ask each candidate
  for its format, timing and the time zone of its day.
- Card policy: **PROPOSED** (cards were chosen in question 10): release stablecoins only after the provider
  confirms the payment is captured and 3-D Secure authenticated, and apply lower limits to card payments,
  because a card payment can be charged back weeks later while a crypto transfer cannot be recalled.
- Chargebacks: **WORKING ASSUMPTION** (the M3 plan, 2026-12-07): the amount a card network takes back when a customer's bank
  disputes a payment is owed by the merchant, who has already been paid in crypto, and comes back if the merchant wins.
  Disputes arriving are built in the sandbox (2026-12-08; [own-gateway.md](own-gateway.md), M3); the rules and the books are
  for the lawyer and the accountant (compliance backlog A16 and D8).
- **WORKING ASSUMPTION** (2026-11-28): PCI DSS. Our own card fields count as handling card data, so no real card is ever
  accepted until the card fields sit on an isolated, certified origin or a certified provider's hosted fields. This is a hard
  launch blocker. Card numbers, CVV and PINs are never stored.

### 12. Price-lock window per payment method, and who absorbs price moves
**ANSWERED** (part): "we will use stable crypto currencies." Stablecoins track the US dollar, so the
remaining exposure is the INR/USD rate.
- **ANSWERED** (2026-11-24): use the partner's price lock. The customer sees the partner's locked rate; if it
  expires before payment, the gateway asks for a new quote. Your company takes no price risk.
- The payment window therefore follows each partner quote's expiry. The sandbox keeps 15 minutes.

## ★ Crypto side

### 13. Coins and networks first
**ANSWERED** (2026-11-24): USDT on Tron; USDT and USDC on Polygon; USDT and USDC on Ethereum; USDC and USDT
on Solana. The final list depends on what the partner supports.
- Network fees on these are paid in TRX, POL, ETH and SOL respectively.
- Built: all seven stablecoins and the four networks are in the sandbox, with each network's address format.
  The sandbox prices, fees and confirmation counts are illustrative; the real ones come from the partner.

### 14. Liquidity venue (exchange or OTC)
**ANSWERED**: "We need rethink or redesign that part from what is there now." Then (2026-11-24): your company
never holds crypto.
- So there are no exchange or OTC accounts of your own: the licensed partner buys, sells and receives the
  stablecoins.

### 15. Custody, with hot and cold wallet limits
**ANSWERED** (2026-11-24): never hold crypto. The partner sends stablecoins, or INR, straight to the
merchant, and receives customers' stablecoins at its own deposit addresses. There are no keys, hot wallets
or cold wallets to manage, so wallet limits do not apply.
- This replaces the sandbox's own liquidity and custody steps (see the plan in Step 3).

### 16. Confirmation counts per network, and the node or data provider
**PROPOSED**: the partner reports when a transfer is final, and the gateway also applies a configurable
confirmation count per network. Starting values, to be confirmed with the partner: Ethereum 12, Polygon 128,
Tron 20, Solana 32 (Solana's "finalized" level). No node or data provider of your own is needed while the
partner sends and receives the transfers.

### 17. Wallet-screening vendor
**ANSWERED**: "Yes" (you want screening vendors). Then (2026-11-24): at launch the partner screens wallets.
Your own vendor (for example Chainalysis, TRM or Elliptic) can be added later behind the gateway's existing
wallet-screening interface.
- Built: merchants' settlement wallets are screened when registered (see question 1: merchants choose stablecoin
  settlement). **PROPOSED** defaults, all configurable:
  - a clean wallet can receive payments only after a **24-hour cooling-off period**, so a merchant can disable a
    wallet it did not add (for example one added with a stolen API key);
  - a risky wallet, or one whose screening could not finish, waits for you to approve or reject it, with a reason;
    a sanctioned wallet can only be rejected;
  - one wallet per network, and a replacement takes over only when it becomes usable;
  - the merchant is notified by webhook of every registration, decision and withdrawal, so it can disable a wallet
    it did not add while that wallet is still cooling off;
  - orders pay out only to the merchant's active wallet for the order's network, which is screened again on every
    order.
- **WORKING ANSWER** (2026-11-28): keep both. A new payout wallet waits 24 hours, a risky wallet needs a named human
  approver, and every decision is logged with who, when and why. Already built: the cooling-off period is a setting, and
  every registration, approval, rejection and withdrawal is saved in a log that cannot be changed, with the person who did
  it, the time, and a reason that every approval and rejection must include.
- **[Lawyer]** Whether the gateway (or the partner) must prove that a merchant controls its settlement wallet
  (self-hosted wallet rules under the Travel Rule), and what may be said to a merchant whose wallet is declined.
  Merchants currently see only "UnderReview" and "NotAccepted".

## Customer verification

### 18. KYC/KYB vendor
**ANSWERED**: "Yes" (you want verification vendors).
- **PROPOSED**: the licensed partner verifies paying customers (KYC); the gateway verifies merchants (KYB)
  through a vendor chosen later.
- Built (2026-12-23, milestone 6): the merchants' side, with a **simulated** vendor that knows eight published test businesses. The vendor
  would hold the papers; the gateway keeps a masked number, the registered name, what was found and the vendor's reference. A reviewer
  decides wherever the answer is not clear, and no merchant takes payments or gets the higher tier without a verified business. **Still
  open:** which vendor, what it costs, and what it must check (compliance backlog A7).

### 19. Real tiers and limits, including daily and monthly totals per customer
**ANSWERED**: "Yes" (daily and monthly limits wanted).
- **PROPOSED** placeholder values in US dollars until your compliance policy sets real ones:

  | KYC level | Per payment | Per day | Per month |
  |---|---|---|---|
  | Basic | 1,000 | 2,000 | 5,000 |
  | Full | 10,000 | 20,000 | 50,000 |

  Payments of 5,000 or more are held for a person to review.
- Built: these limits are enforced per customer over a rolling 24 hours and 30 days, ignoring expired and
  refunded orders. Each value is a setting (for example `Gateway__Compliance__BasicKycDailyLimit`).
- **WORKING ANSWER** (2026-11-28): start conservative: a low cap per transaction, a daily cap per merchant, a velocity
  limit, and a higher tier only after full KYB. Every limit is a setting. The accountant and lawyer set the final numbers.
  The per-customer table above stays as it is; the merchant-side limits are built in milestone 2
  ([own-gateway.md](own-gateway.md)).
- Built (2026-11-28, first slice of milestone 2): a cap on one payment (₹25,000), a daily limit per merchant (₹100,000), a
  limit on tries with one card or UPI address (5 in an hour) and on a merchant's tries (60 in 10 minutes), and a higher tier
  for merchants you list as verified after full business verification (₹100,000 and ₹1,000,000). Rupees only. Every figure is
  a setting under `Gateway:Risk`, and every one is a placeholder for the lawyer and accountant to replace. A payment over a
  limit is refused before the payment network is asked, so it says nothing was charged.

## Commercials

### 20. Fees, spread, minimum fee, network-fee payer, minimum and maximum order
**ANSWERED**: "none for now" (nothing decided yet).
- **PROPOSED**: everything stays configurable. The sandbox keeps a 1.5% fee and 0.5% spread so the fee
  maths stays tested, and the 10 to 10,000 USD order range stays as a placeholder. The partner's network fee
  is shown to the payer as a separate line.
- **WORKING ASSUMPTION** (2026-11-28): GST at 18% on our fees, with the fee and the GST as separate lines on every
  settlement report and invoice. Interest or float income is taxable service income, to be confirmed. Refunds reverse the
  fee and its GST in the same period, with a credit-note record. **M3 note (2026-12-07):** the M3 plan assumes instead that
  when a merchant refunds a payment after it was paid, the gateway keeps its fee and the GST on it and raises no credit note;
  refunds after settlement are built that way. The two assumptions differ, and the accountant decides (compliance backlog D3). 1% TDS under section 194S may arise on the crypto leg: a
  configurable ledger line, off in sandbox. **PROPOSED** default: the GST is added on top of the service fee (the merchant
  pays the fee plus GST) and does not apply to the spread.
- Built (2026-11-28): the GST is charged as proposed, 18% of the service fee on top of it (`Gateway__Pricing__GstBasisPoints`),
  taken from the amount converted and shown as its own figure on the quote and as its own ledger line (`gst_payable`, a
  liability). The TDS line, credit notes and the month-end report are not built yet.
- **[Accountant]** How fees, spread and any crypto movements are taxed and invoiced, including TDS on
  crypto transfers: who deducts the TDS in our flow, whether the GST goes on top of the fee or inside it, and whether it
  applies to the spread.

### 21. Expected volume
**ANSWERED**: "none for now" (no estimate yet).
- **PROPOSED**: build for low volume now, in a way that scales: a stateless API with all state in
  PostgreSQL, so more instances can be added later.

## Product and engineering

### 22. Customer experience, brand name and domain
**ANSWERED** (part): a hosted checkout page plus an API for merchants (question 2).
- **WORKING ANSWER** (2026-11-28): do a trademark search before any public use of a name or domain, and keep the
  placeholder (`gateway-processor`) until it is cleared. **[Lawyer]** The trademark search.
- Brand name and domain: **OPEN**. The checkout page shows the merchant's name and no gateway brand yet; once a
  domain is chosen, it becomes `GATEWAY_DOMAIN` for the HTTPS proxy, which then gets its certificate by itself, and
  the checkout links use it.

### 23. Hosting (cloud, region, budget)
**ANSWERED**: "for now locally but we would have to scale up in the future if needed."
- **WORKING ANSWER** (2026-11-28): host in India. Keep encrypted off-site backups in India too, with the `age` private key
  held by two people (each holds a copy, so one person's absence cannot block a restore; say if you meant a split key
  instead), and test a restore every quarter. Not done yet: the host and region are not chosen, no off-site copy is set up,
  nobody is named as a key holder, and the quarterly restore test is not scheduled
  ([compliance-backlog.md](compliance-backlog.md)).
- **PROPOSED**: run locally with Docker Compose. When you move to the cloud, choose a region in India
  (see question 9).
- Built (2026-11-26): the API as a container image, started with PostgreSQL behind an HTTPS proxy (Caddy) by one
  command, checked end to end in CI. The same setup runs on a single server once a domain points at it. Still
  **OPEN**: which provider and region, and whether to use its managed database and secret store (recommended for
  real money) instead of the database container and a settings file.
- Built (2026-11-26): nightly encrypted database backups, each restored and checked before it is kept, with a
  restore command for drills and recovery and an optional off-site copy. Still **OPEN**: where off-site copies go
  (part of choosing the provider), and point-in-time recovery from a managed database.
- **[Lawyer]** Whether payment and personal data must be stored in India, and what that means for the hosting and
  backup locations (see question 9).
- **[Lawyer]** How long backups may and must be kept: records you must keep for years versus personal data you
  must not keep longer than needed. Backups are deleted on this server after 14 days; off-site retention is set at
  the storage provider.

### 24. Confirm the stack (.NET 10 + PostgreSQL)
**ANSWERED** (you asked me to decide): keep .NET 10 and PostgreSQL. The gateway is already built and tested
on them; .NET's `decimal` gives exact money arithmetic; .NET 10 is a long-term support release; and
PostgreSQL's transactions and constraints are what keep the ledger correct.
- **Added 2026-12-28:** Flutter (Dart) for the wallet's app, so that one code makes the app for phones, Linux, the web, Windows and Mac. The rules for
  money stay on the server.

### 25. Repository: rename or move?
**WORKING ANSWER** (2026-11-28): do it only after question 22 is decided, and keep a redirect.
- **PROPOSED**: rename `Market-Seasonality-Explorer` on GitHub (Settings, General, Repository name), for
  example to `crypto-payment-gateway`. Only you can do this; GitHub redirects the old links, as long as nobody creates a
  new repository under the old name. The name itself waits for the trademark search in question 22.

### 26. QuantFOPlatform: keep developing it, or pause it?
**ANSWERED** (you asked me to decide): pause it. It is in a stable state (it builds, 60 tests pass and CI is
green on its branch), so nothing is lost, and work can resume at any time.

### 27. Operations and timeline
**WORKING ANSWER** (2026-11-28): no launch date until the payment aggregator position is settled. Alerts go to at least two
people, with a named out-of-hours owner and an escalation path (who is called when the first person does not answer).
Still **OPEN**: the people, and who covers reviews and refunds around the clock.
- Built: daily reconciliation records every difference between providers' reports and the books, and merchant
  webhooks record deliveries that failed. Someone needs to check both each morning. A payment missing from the
  books means a customer has paid for an order that has not moved.
- Built: the reviewer console at `/review` shows both, with held payments and wallets to review, on one page with a
  count for each, so the morning check is one sign-in. Who does it, and who covers when you are away, is still
  **OPEN**.
- Built (2026-11-26): email alerts for held payments and wallets nearing or past the review limit, reconciliation
  differences, failed notifications and failed backups, with reminders and an all-clear. Still **OPEN**: which
  addresses receive them, and who answers an URGENT alert at night or on holiday.
- Built (2026-11-28): the alert check also emails, as URGENT, a payment stuck between the payment network and its order
  (approved but not captured, or captured but not recorded, for 30 minutes) and an approval the gateway gave up on
  (the customer may be debited, so someone checks the network's own report). The times are settings.
- Built (2026-11-27): the reviewer console shows the last backup, the problems the alert check sees, and the alert
  emails sent, so the morning check also covers whether last night's backup worked and whether anyone was emailed.
