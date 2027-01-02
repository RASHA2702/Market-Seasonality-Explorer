# Fiat-to-Crypto Gateway (sandbox foundation)

A payment gateway for merchants that works between money and crypto in both directions: a customer pays in rupees (by
UPI, card, netbanking or bank transfer) and the merchant is settled in stablecoins (fiat to crypto), and the other way
round, a customer pays in stablecoins and the merchant is settled in stablecoins or in rupees (crypto to fiat). Both
directions are built, in the sandbox; the plan and what is left are in [docs/own-gateway.md](docs/own-gateway.md). On top of it a wallet
for people has been started, with which a visitor to India will add money from home and pay shops there ([docs/wallet.md](docs/wallet.md)).
This repository is the **sandbox-only foundation**: the money handling, safety rules and API are real and tested, but
every bank, exchange, custodian and KYC provider is simulated.
**No real money can move**: the API refuses to start in any mode other than `Sandbox`, and refuses any
provider setting that looks live (a non-test environment or URL, or a live-looking key).

> This repository was created as `Market-Seasonality-Explorer`. Consider renaming it on GitHub
> (Settings → General → Repository name), for example to `fiat-crypto-gateway`.

## What works today

| Area | Status |
|---|---|
| Currencies | All 156 circulating ISO 4217 currencies with official minor units (JPY 0 decimals, USD 2, KWD 3). Sandbox prices exist for 14 of them; the rest need a real FX source. |
| Crypto assets | Identified by symbol **and** network (USDC on Ethereum ≠ USDC on Solana). Sandbox: the stablecoins chosen for launch (USDT on Tron; USDT and USDC on Polygon, Ethereum and Solana), each network's native coin (TRX, POL, ETH, SOL), and BTC. |
| Quotes | Price route with freshness and no-look-ahead checks, service fee (rounded up) with GST on it (18%, `Gateway__Pricing__GstBasisPoints`) as a separate figure, spread, network fee, crypto rounded down, min/max limits, 60-second expiry. A merchant can have its own fee terms (see Merchant fees). |
| Orders | Paid out only to the merchant's active settlement wallet for the quote's network, which is screened again on every order. Explicit state machine: fiat captured → compliance → buy → send → confirmations. Late or wrong-amount payments are refunded, never converted. |
| Payments in crypto | A merchant asks for a price in rupees and says which stablecoin the customer pays in (USDC or USDT on Ethereum, Polygon, Solana or Tron). The customer is given an address for that payment alone and the exact amount to send within 30 minutes; the gateway watches it, counts confirmations, screens the paying wallet, and pays the merchant in the same stablecoin to its active settlement wallet, less the fee, the GST on it and the network fee. A wrong amount or a late deposit is refunded to the paying wallet. In the sandbox the network is simulated; nothing here moves real crypto. Merchants see the same neutral statuses and signed notifications as for orders. The customer pays on a page the gateway hosts, which shows what to send and where (with buttons to copy them), counts down the time, shows the confirmations as they come and explains a refund. |
| Rupee settlement | A merchant can be paid in rupees instead of the stablecoin (crypto to fiat, milestone M9): a quote fixes the merchant's share from the price (spread, fee, GST on the fee and the payout network's charge taken from it, each rounded up, adding up to the price exactly) and picks the payout network (UPI, IMPS, NEFT or RTGS) whose limits hold what is left. The merchant registers the account it is paid into (below). Once the customer's payment is confirmed and approved, the stablecoin is sold on a simulated exchange, and the rupees go to that account over a simulated payout network (UPI at once; IMPS, RTGS and NEFT with their own times and charges; and test accounts whose payouts fail on purpose). The books show the sale and the payout. A payout that fails because the network is down is sent again; one the bank sends back, or whose account was withdrawn, waits for a person, who can send it again or to the account the merchant has in use now (migration 021). Such payments are stored in PostgreSQL, with every payout attempt (migration 020), and merchants ask for them through the API (`"settleIn":"INR"`), with the payout and its bank reference in the answer. Reviewers see payouts waiting for them in the console, are alerted to ones that wait, cannot be sent or never confirm, and the exchange's and the payout network's reports are reconciled with the books daily. The payout limits and charges are placeholders, not the banks' rules. If a merchant's rupees can never be delivered, returning them to the customer is not built (compliance backlog A11). |
| Ledger | Double entry, balanced per asset, append-only. Every order leaves the customer liability at exactly zero. |
| Compliance | KYC level with per-payment, rolling 24-hour and rolling 30-day limits per customer; a country allow-list (India only by default) or block-list; sanctions match; wallet screening. Fails closed: a screening outage means human review, never approval. A reviewer queue (with a 24-hour overdue flag) and an append-only log of every decision; money from rejected orders is frozen and reported, and refunded only after an explicit release. |
| API | API-key auth (only SHA-256 hashes are stored), idempotent order creation, signed and deduplicated webhooks, per-client data isolation. |
| Payment processor | The gateway collects rupees with its own processor, which takes cards, UPI, netbanking and bank transfers. In the sandbox it talks to four simulated networks that accept **test numbers, addresses, banks and transfers only**: any other card number, even a valid one, is refused, and nothing typed is ever stored or logged (an attempt keeps only the brand and last four digits, the UPI address, or the bank's name; a bank transfer keeps the account made for it). Each try to pay is kept as a payment attempt with its full history, an order is charged once, and a background sweep finishes whatever a crash left half done. |
| Risk rules | Before the payment network is asked, a payment is checked against settings: rupees only, a cap on one payment, a daily limit per merchant, and limits on tries with one card or UPI address and by one merchant. A merchant whose business is verified can be given higher caps. A payment over a limit is declined and recorded with its own reason, and nothing is charged. The numbers are placeholders for your lawyer and accountant. |
| Merchant refunds | A merchant refunds all or part of a card, UPI, netbanking or bank transfer payment it has been paid for, through the API (`POST /v1/orders/{id}/refunds`), in several parts if it likes, within 180 days, and never more than was taken. The gateway's processor returns the money to the customer at once, and the merchant owes it to the gateway from then on, up to a limit (₹50,000 to start), and it is taken out of the merchant's next settlements in stablecoins (M4, see Merchant balance and statement). Each refund is booked, listed on the processor's daily report and reconciled, and the merchant is notified by webhook. If the payment network cannot be reached, the refund waits and is sent later, never twice. The figures are placeholders for your lawyer and accountant. |
| Card disputes | When a customer's bank disputes a card payment, the card network takes the disputed amount back at once and tells the gateway, which records the dispute, books what the merchant now owes and tells the merchant by webhook. The merchant has 7 days to answer once, in its own words, or to accept it (`/v1/disputes/{id}/evidence`, `/accept`); the card network then rules. A dispute left unanswered is lost when its deadline passes, and the gateway closes it by itself; one the network rules for the merchant gives the money back, and the books show it. A disputed payment is never also refunded. The reviewer console lists every merchant's disputes and the refunds still waiting for the card network, and an alert email warns when a deadline is near. In the sandbox, the simulated card network opens a dispute and rules on it when asked (`POST /v1/sandbox/orders/{id}/dispute`, `POST /v1/sandbox/disputes/{id}/decide`). The deadline and the rules are placeholders for your lawyer and accountant. |
| Merchant balance and statement | A merchant reads what the gateway is holding for it and has not yet sent, and what it owes the gateway for refunds and disputes (`GET /v1/balance`), and a statement over any period of up to a year: the balances at the start and at the end, the totals by type and every movement (the fee, the GST, what was due and sent, the network's charge, a refund, a chargeback and its reversal) with the payment each belongs to (`GET /v1/statement`). Nothing is stored beside the ledger: the figures are read from its entries, which are tied to a merchant through their payment, so they cannot disagree with the books, and the reviewer's ledger check (in the API and on the console) also says whether every entry that touches a merchant's accounts belongs to a merchant. What a merchant owes is taken out of its next settlement in stablecoins, whether the customer paid in rupees or in a stablecoin, when that falls due: the crypto worth the debt at the payment's market rate is kept back (never more than the settlement), the rest is sent, and the debt goes down by what was taken; a settlement taken whole is complete with nothing sent. The order or payment shows it (`setOff`) and the statement has two more types, `SettlementSetOff` and `OwedRepaid` (migrations 029 and 030). A reviewer reads the merchants that owe, since when and whether anything waits to take it from (`GET /v1/review/merchants/owing`), and an alert says when one has owed for a week with nothing to take it from. |
| Payout schedule | A merchant is paid on a schedule instead of the moment its crypto is bought: `Immediate` (as before) or `Daily`, with a cut-off time in UTC and a delay of 0 to 30 days, so with a cut-off of 18:00 and a delay of 1 day a payment bought at 12:00 is paid at 18:00 the next day. The gateway sets one for everyone, and a merchant can be given its own; a merchant reads it (`GET /v1/settlement/schedule`). When a payment falls due is fixed once, when its crypto is bought (a payment in rupees) or when it is approved (a payment in a stablecoin), is shown on it as `settlementDueAt` and never moves; until then it waits, the books show the money as waiting to settle, the balance says when the merchant is next paid (`nextSettlementAt`), and the database refuses to send before the time. Calendar days in UTC, with no bank-holiday calendar. The figures are placeholders for your lawyer (compliance backlog A4). |
| Hosted checkout | Every order comes with a signed link to a mobile-first page the gateway hosts. The customer sees the merchant, the amount in rupees and the deadline, and pays by UPI, card, netbanking or bank transfer (to an account made for that payment). The details go to the gateway's own processor; the page handles the bank's check (a one-time password, approving a UPI request, or approving at the customer's own bank) and says in plain words why a payment did not go through, with the forms back to try again. Nothing typed is ever put back into a page or an address. Customers see only "waiting for payment", "payment received", "refund started", "refunded" or "expired": compliance holds look like any received payment. The page loads nothing from other sites and cannot be framed. |
| Merchant accounts | The gateway keeps its own merchants. A reviewer opens an account with a reason; it takes no payments until its business is verified and a reviewer activates it, and can be suspended and resumed. Its name, its limits, its fees and its payout schedule are set by staff without a restart, and everything done to it is kept with who did it, when and why. A suspended merchant gets no new business, while its customers' payments already under way go on and it can still refund, answer disputes and read its books. API keys are the merchant's own: staff see the last four characters and can only revoke one. All of it is done on the reviewer console or through the API. The merchants written in the settings go on working as before. |
| Business checks | Before it can take payments, a merchant sends the number its business is registered under, and a verification company (simulated) says what it knows about it. A business in the merchant's own name with nothing found is verified at once. Any other waits for a reviewer, who sees what was found and approves or rejects it with a reason; one on a sanctions list can never be approved. Only a merchant with a verified business can be activated, resumed or put on the higher limits, and the database holds to that too. The gateway keeps what the company found and its reference, never the whole number or any papers. In the sandbox only the eight published test businesses can be checked. |
| Merchant's own page | A merchant signs in at `/merchant`, on a phone or a computer. Staff make it a link that works once, for 7 days; with it the merchant chooses a password and adds the account to an authenticator app. It then sends its business to be verified, makes and revokes its own API keys, says where its notifications go and gets the secret they are signed with, and sets the address its customers return to. An API key can do none of this, so a stolen key cannot make another key or send the notifications elsewhere. What the gateway must read back (the authenticator key, the webhook secret) is encrypted with a key kept only in the settings. |
| Merchant's dashboard | On the same page a merchant sees what the gateway holds for it, what it owes and when the next payout is due; finds its payments by their ID or the customer's; opens one to see its steps, its fees and how the customer paid, and refunds it; answers or accepts a dispute before its deadline; reads its statement; and adds or withdraws the wallets and accounts it is paid on. It says what is still missing before the first payment. A person who signed in and the merchant's server with its key work by the same rules and limits; only the server takes payments. A payment being looked at is "On hold", never why. |
| People's wallets | The first three steps of an app in which people keep money in one country and spend it in another. A visitor to India signs up with an email address and a password, and sends the numbers of a passport and a visa. Staff see both papers and approve them, and from then until the visa ends the person can add money with a foreign test card, having seen the exchange rate and the fee first, and pay test shops. What is left goes back to the card, also after the visa has ended. They can freeze the wallet, also from another device when the phone is gone. The balance is in rupees, is always what its movements add up to and never goes below nothing; each movement is in the ledger, and staff see whether all wallets add up. The app runs on Linux and in a browser, which gets it from the gateway at `/wallet/`. Test money and made-up people only ([docs/wallet.md](docs/wallet.md)). |
| Settlement wallets | Each merchant registers one wallet per network to be paid into. Every new wallet is screened: a clean one can receive payments only after a 24-hour cooling-off period, so a merchant can disable a wallet it did not add; a risky one, or one whose screening could not finish, waits for a reviewer; a sanctioned one can never be approved. Merchants see only neutral statuses. |
| Payout destinations | A merchant paid in rupees registers a bank account (account number and IFSC) or a UPI address. The payout partner confirms the account exists and says whose it is; the gateway keeps only the partner's reference and a masked form (`Test Bank XXXX0001`), never the account number. An account in the merchant's own name is usable after a 24-hour cooling-off period; any other name, or a risky holder, waits for a reviewer; a sanctioned holder can never be approved. One destination of each kind is in use at a time, and the merchant is told of every change by webhook. In the sandbox only the published test accounts are accepted (listed in [docs/own-gateway.md](docs/own-gateway.md)). Stored in PostgreSQL (migration 019) and registered through the merchant API (`/v1/payout-destinations`). A reviewer sees the ones waiting in the console, with the name the bank holds beside the merchant's own, and approves or rejects them; one left waiting too long raises an alert. |
| Reconciliation | Every morning (India time), each provider's settlement report for the previous day (the one that collects rupees, and the custody partner for crypto in both directions) is compared with the books by the provider's own IDs. Movements missing on either side, different amounts and duplicates are recorded for a person to check; the books are never changed automatically. The day before is checked again, so a movement reported a day late clears. |
| Merchant webhooks | Every order status change a merchant may see, and every change to its settlement wallets, is posted to its webhook URL, signed with its own secret. A merchant sets the URL itself, and the gateway then calls it only on the public internet, never an address inside its own network. A notification is saved in the same transaction as the change, so it is never lost or invented; one order's notifications arrive in order; failures are retried with backoff for about 3 hours, then recorded as given up. Reviewers can see each delivery's state and send a given-up notification again. |
| Reviewer console | One page at `/review` for the compliance officer: held payments to decide, frozen payments to release, wallets and payout accounts to review, payouts of rupees waiting for a person (send again, or to the merchant's account in use), bank transfer money not finished with, merchants that owe the gateway, reconciliation differences, notifications that failed, the merchants themselves (open an account, make a sign-in link, decide about a business, activate, suspend, change limits and terms, revoke a key), the people with a wallet (decide about a passport and visa, freeze a wallet, see their card money), whether the ledger balances and the merchants' books add up to it, and the state of the backups and alerts (the last backup, the problems the alert check sees now, and the alert emails sent). Reviewers sign in with their own username, password and a code from an authenticator app; the session lives only in the page's memory and ends after 30 minutes without activity. |
| Reviewer sign-in | One account per person, with two-factor authentication (a password and a 6-digit authenticator code, each code usable once). Five failures in a row pause sign-in for 15 minutes; sign-in requests are rate-limited per address. Sessions end on sign-out, after 30 idle minutes or 12 hours, or when the account changes. Every sign-in, failure and sign-out is logged, and the console tells a reviewer about failed attempts since their last visit. A setup command creates the account's settings and shows the authenticator QR code. |
| Storage | In memory (default, for development) or PostgreSQL: durable, and safe to run as several API instances. The schema enforces the same rules as the code (balanced ledger, legal state transitions, one order per quote). |
| Containers and HTTPS | The API as a small container image (no shell, non-root, read-only), started with PostgreSQL behind an HTTPS proxy (Caddy) by one command. Caddy gets and renews certificates by itself: a local one for this machine, a public one for a real domain. The reviewer console and review API answer only from private networks (configurable), and per-client sign-in limits use the address the proxy saw, which clients cannot fake. Checked end to end in CI, which also takes on a new merchant there, from its sign-in link to its first payment, and signs somebody up for a wallet, up to their first payment. |
| Database backups | Every night (and at start), the database is dumped, restored into a scratch database and checked (the ledger balances, nothing is missing), then encrypted to a key you keep off the server. Old local copies are pruned; new ones can be copied off-site. A restore command recovers any backup into a new database, never over the live one. CI backs up, restores and compares on every push, and runs a gateway on the restored copy, where a merchant must still be able to sign in and use its key, and somebody with a wallet to sign in and find their money. |
| Email alerts | Every 5 minutes the gateway checks for held payments, new wallets, payout accounts, merchants' businesses and people's passports with something found waiting long for review (and for a held payment again when its 24-hour limit passes), payments stuck between the payment network and their order, payouts of rupees that wait for a person, cannot be sent or never confirm, bank transfer money not finished with in time, money stuck between somebody's card and their wallet, reconciliation differences, notifications given up on, and failed or missing backups. Someone is emailed when something new appears, reminded while problems stay open, and told once when all is clear. Emails carry no customer details and link to the console. |
| Tests and CI | 4,564 .NET tests (329 of them against a real PostgreSQL in Docker, and 84 in a real browser), 660 database constraint tests, 345 tests of the wallet's app, which is also built for Linux and for browsers, a check of the whole container stack through the HTTPS proxy, and a secret scan, run on every push. |

What it does **not** do yet, and what is needed to get there, is in
[docs/decisions.md](docs/decisions.md).

## Run it locally

Prerequisites: .NET SDK 10.

1. Create an API key and its hash. The gateway stores only the hash.

   ```bash
   key=$(openssl rand -hex 32)
   echo "Your sandbox API key: $key"
   export Gateway__ApiKeys__Clients__0__ClientId=local-dev
   export Gateway__ApiKeys__Clients__0__KeySha256=$(printf '%s' "$key" | sha256sum | cut -d' ' -f1)
   ```

2. Start the API (in the same shell). For local testing, new settlement wallets are made usable at once instead
   of after the usual 24-hour cooling-off period:

   ```bash
   Gateway__Settlement__CoolingOffHours=0 ASPNETCORE_URLS=http://127.0.0.1:5080 dotnet run --project src/FiatCryptoGateway.Api
   ```

3. In a second shell (set `key` to the same value), register the wallet you are paid into, then walk an order
   through:

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/settlement/wallets \
     -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
     -d '{"network":"ethereum","address":"0x1111111111111111111111111111111111111111"}'
   ```

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/quotes \
     -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
     -d '{"sourceCurrency":"INR","sourceAmount":"10000.00","destinationAsset":"USDC@ethereum"}'
   ```

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/orders \
     -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
     -H "Idempotency-Key: $(uuidgen)" \
     -d '{"quoteId":"<quoteId from above>","customerId":"cust_verified"}'
   ```

   Open the order's `checkoutUrl` in a browser to pay as a customer would, by UPI, card, netbanking or bank transfer (the page
   lists the test addresses, cards and banks to use), or simulate the payment directly:

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/sandbox/orders/<orderId>/pay -H "Authorization: Bearer $key"
   ```

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/sandbox/orders/<orderId>/confirm -H "Authorization: Bearer $key"
   ```

   ```bash
   curl -s http://127.0.0.1:5080/v1/orders/<orderId>/ledger -H "Authorization: Bearer $key"
   ```

4. A customer can also pay **in crypto**. The merchant asks for a price in rupees, in a stablecoin, and the answer gives the
   address and the exact amount to send (the wallet from step 3 is where the merchant is paid):

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/crypto-payments \
     -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
     -H "Idempotency-Key: $(uuidgen)" \
     -d '{"priceCurrency":"INR","priceAmount":"10000.00","payAsset":"USDC@ethereum","customerId":"cust_verified"}'
   ```

   The answer's `checkoutUrl` is the page to send the customer to (open it in a browser to see what a customer sees). In
   the sandbox the page has a form that pays from a made-up test wallet: the exact amount confirmed at once, the exact
   amount still waiting for the network, or too little. Or do the same through the API: simulate the customer sending the
   crypto (the exact amount, from a made-up wallet, confirmed at once), then the blocks that confirm the merchant's payout:

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/sandbox/crypto-payments/<paymentId>/deposit -H "Authorization: Bearer $key"
   ```

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/sandbox/crypto-payments/<paymentId>/confirm -H "Authorization: Bearer $key"
   ```

   ```bash
   curl -s http://127.0.0.1:5080/v1/crypto-payments/<paymentId>/ledger -H "Authorization: Bearer $key"
   ```

   Add `{"amount": 100}` to the deposit to see a wrong amount refunded, or `{"from": "0x7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e"}`
   to see a risky wallet held (the merchant just sees `OnHold`).

   To have the merchant **paid in rupees** instead, register a bank account or UPI address first (see
   [Payout destinations](#payout-destinations); for local testing `Gateway__Payouts__CoolingOffHours=0` makes it usable at
   once), then ask for rupees. No settlement wallet is needed:

   ```bash
   curl -s -X POST http://127.0.0.1:5080/v1/crypto-payments \
     -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
     -H "Idempotency-Key: $(uuidgen)" \
     -d '{"priceCurrency":"INR","priceAmount":"10000.00","payAsset":"USDC@ethereum","customerId":"cust_verified","settleIn":"INR"}'
   ```

   The customer pays exactly as before. The answer's `terms` show the rupee split (`spread`, `serviceFee`, `gst`, `payoutFee`
   and `settlementAmount`, in `INR`) and the `payoutNetwork` (`UPI`, `IMPS`, `NEFT` or `RTGS`, the first whose limits hold the
   amount among those reaching a destination the merchant has in use), with `payoutDestinationId`. Once the customer's payment
   is confirmed, the stablecoin is sold and the rupees are paid out; the payment then shows `payout`: the network, the amount,
   the masked destination, the network's `reference` (a UTR, to find it on a bank statement), the `attempts` and when it was
   sent and confirmed. Over UPI this happens at once; IMPS takes a minute, RTGS five and NEFT half an hour in the sandbox, and
   the background worker carries the payment on. The statuses go `Sold`, `PayoutInitiated`, then `Completed`, or
   `PayoutFailed` with a reason (`PAYOUT_NETWORK_UNAVAILABLE` and `PAYOUT_FAILED` are retried by themselves;
   `PAYOUT_DESTINATION_REJECTED` and `PAYOUT_LIMIT_EXCEEDED` wait for a person). Refusals: `NO_PAYOUT_DESTINATION`,
   `PAYOUT_AMOUNT_NOT_SUPPORTED`, `PRICE_MUST_BE_IN_SETTLEMENT_CURRENCY` and `UNSUPPORTED_SETTLEMENT`.

### Keep data in PostgreSQL

By default everything is lost when the API stops. To keep it, start the local database and point the API
at it (same shell as step 1):

```bash
cp .env.example .env
docker compose up -d
```

```bash
export Gateway__Storage__Provider=Postgres
export ConnectionStrings__Gateway="Host=127.0.0.1;Port=5433;Username=gateway_app;Password=<POSTGRES_PASSWORD from .env>;Database=gateway"
```

The API applies database migrations at startup; set `Gateway__Storage__ApplyMigrationsOnStartup=false` to
apply them yourself with `db/migrate.sh` instead. Several API instances can share one database.

### Reviewer accounts

Reviewers (the compliance officer, and anyone who later shares the work) each have their own account and sign in
with a password and a 6-digit code from an authenticator app (Google Authenticator, Microsoft Authenticator,
1Password and others). There are no reviewer API keys: an API client with `Role=Reviewer` stops the API at startup.

Each reviewer runs the setup command on their own computer:

```bash
dotnet run --project src/FiatCryptoGateway.ReviewerSetup
```

It asks for a username and a password (typed twice, not shown), draws a QR code to scan with the authenticator app,
checks one code from the app, and prints four settings: the username, display name, a hash of the password (never
the password itself) and the authenticator key. Set them where the API runs, then restart it:

```bash
export Gateway__Review__Reviewers__0__Username=<from the setup command>
export Gateway__Review__Reviewers__0__DisplayName=<from the setup command>
export Gateway__Review__Reviewers__0__PasswordHash=<from the setup command>
export Gateway__Review__Reviewers__0__TotpSecret=<from the setup command>
```

For a second reviewer use `__1__` (`-- --index 1` makes the command print that), and so on. The authenticator key
lets anyone make that reviewer's codes: keep these values in a secret store or environment variables, never in a
committed file or a chat. To change a password or replace a lost phone, run the command again and replace the
settings; the reviewer's open sessions end on restart. Removing a reviewer's settings ends their access.

Sign-in rules, each a setting under `Gateway:Review`: five failures in a row pause sign-in for 15 minutes
(`MaxFailedAttempts`, `LockoutMinutes`); each network address may try 10 times a minute (`SignInAttemptsPerMinute`);
a session ends after 30 minutes without use or 12 hours in all (`SessionIdleMinutes`, `SessionMaxHours`). Every
sign-in, failure, pause and sign-out is recorded with the reviewer and the time; with PostgreSQL that log is
append-only.

Sandbox test customers (all in India unless noted): `cust_verified`, `cust_basic` (1,000 USD per payment,
2,000 per day, 5,000 per month), `cust_unverified`, `cust_sanctioned`, `cust_blocked_country` (North Korea)
and `cust_foreign` (United Kingdom, refused by the India-only rule). Special wallet addresses that trigger compliance outcomes
are listed in `src/FiatCryptoGateway.Sandbox/SandboxCompliance.cs`.

### Reviewer console

Open <http://127.0.0.1:5080/review> and sign in with your username, password and the current code from your
authenticator app. After sign-in the page says when you last signed in and warns about failed attempts since then.
One page shows everything waiting for a person, and how the gateway itself is doing, with a count or a state for each:

| Section | What you can do |
|---|---|
| Held payments | Payments paid by card or UPI and payments made in crypto, together, longest-waiting first, with the screening reasons and an "Overdue" flag after 24 hours (a payment in crypto also shows the paying wallet). Approve or reject; a rejected payment stays here until you freeze it and record the reference of the report you filed. A card or UPI payment held by the risk rules alone can instead be refunded to the customer at once. |
| Frozen payments | Release one for refund (by card or UPI, or in crypto: the crypto goes back to the paying wallet, less the network fee). |
| Wallets to review | New settlement wallets whose screening found risk or could not finish, with the screening detail. Approve or reject; a sanctioned wallet can only be rejected. |
| Payout accounts to review | Bank accounts and UPI addresses merchants want to be paid in rupees into, whose holder's name is not the merchant's own or whose holder looks risky: the name the bank holds beside the merchant's, how they compare, the partner's screening, and the masked account. Approve or reject, each with a reason; a sanctioned holder can only be rejected. |
| Payouts waiting | Rupees owed to merchants that the gateway will not send by itself, longest-waiting first: a sold payment whose account the merchant withdrew, or a payout the bank sent back, that hit a limit or ran out of attempts. Each shows why, how often it was sent, the payment's account and the account the merchant has in use now (both masked). "Send again" (after a failure, to an account still the merchant's) or "Send to the account in use", each with a reason; only the decisions that can be taken are offered. Nothing is recorded unless the payout network confirms that it took the payout. Without an answer, try again: a payout it took is found, not sent twice. If the one it took goes to another account than the one you chose, that payout is recorded for its own account, and you are told that your decision was not carried out. |
| Card disputes | The disputes still going, of every merchant, nearest deadline first: the amount, the reason and where each stands in words, the time the merchant has left (outlined, with a red badge, once it has `DisputeDeadlineWarnHours` or less), the card network's case number, and on request the merchant's answer, the dispute's history step by step and the notifications sent to the merchant. "Recently ended" lists the last 50 that were won or lost, and how each ended. You only watch: the merchant answers and the card network rules, so nothing here can be changed. |
| Refunds waiting for the payment network | Refunds merchants asked for that the payment network has not confirmed, longest first, red once one has waited `RefundPendingAfterMinutes`. The gateway sends them again by itself, so nothing here needs a decision. |
| Bank transfers waiting | Money that arrived by bank transfer and is not finished with (not yet matched to a payment, paying one that is not completed, or waiting to be sent back), the money that arrived first first, with the sender as the bank names them (the account hidden but for its end), the account it was sent to, the merchant and order where known and how long it has waited, marked once that is long enough to be reported; and what was sent back lately. The gateway deals with it by itself, so nothing here needs a decision. |
| Merchants that owe | The merchants that owe the gateway money (a refund it paid after the merchant was paid, or a card dispute the network took back), the one that has owed longest first: what each owes in each currency and since when, for how many days, when its next payment falls due, and whether any payment of the merchant is waiting to be paid out. A merchant with nothing waiting that has owed `MerchantOwesAfterDays` days or more is outlined with a warning badge: the same merchants the alert email reports, counted on the gateway's clock. You cannot record a repayment or write a debt off here yet, so a debt stays until a settlement takes it. |
| Reconciliation | The latest run for each provider and day, with every difference; reconcile a finished day. With no differences it names the newest day checked, not the run made last. |
| Failed notifications | Merchant notifications given up on in the last 7 days, with the last error. "Send again" gives one another attempt, for example after the merchant has fixed its endpoint. |
| Merchants | Everyone with an account, the newest first, with where each one's business stands and a count of those to decide about, ready to activate, not active yet and suspended. Open an account; show one to see its limits, fee, payout schedule, sign-in, open link, where its notifications and customers go, its business with what was found about it, its API keys (the last four characters) and its whole history. Make a link to set up its sign-in, approve or reject its business or take the approval back, activate, suspend and resume it, change its name, limits or terms, take its sign-in away, stop its notifications, remove its return address, or revoke a key: each with a reason. Merchants in the settings are listed last and are changed there. See [Merchant accounts](#merchant-accounts). |
| People with wallets | Visitors who signed up for a wallet in the app: whose passport and visa wait for a decision, longest first, with what the verification company found, and who signed up last (50). Find the person in front of you by the address they sign in with. Approve only with the person, the passport and the visa there; or reject, or take an approval back. A passport that was reported lost, a person on a sanctions list and a visa that has ended cannot be approved. Freeze the wallet of somebody who lost their phone, and lift what staff froze; a freeze by the person is only theirs to lift. Each takes a reason, which the person is never told, nor what was found. Shown too: what is in the wallet, what the app tells the person, earlier papers, what they did with cards (each with the rate, the fee, the card's last four digits, where it stands and what the app told them) and the whole history. The tile counts who waits, and turns red only when something was found: the others wait until the person comes. |
| Card money on its way | The money of everybody that has left a card and is not in the wallet yet, or has left a wallet and is not back on the card, whatever has waited longest first, with the card network's reference. It is marked, and its tile turns red, once it has waited long enough to be reported. The gateway brings it to its end by itself, so nothing here needs a decision. |
| Ledger | Whether the whole ledger balances; in the "Merchants' books" tile, whether the merchants' figures add up to it: every entry on a merchant's account must belong to one merchant's payment, and the tile says how many do not; and in the "People's wallets" tile, whether what people have in their wallets is what the ledger says they are owed, with how many wallets there are and what they hold. |
| Backups and alerts | The problems the alert check sees right now (urgent first), the state of the database backups (the last successful one, and the last seven attempts with their size and any failure), and the alert emails sent lately with what each reported. The "Open problems" and "Last backup" tiles at the top turn red when something needs you. The open problems are checked each time the page refreshes, so they show even while alert emails are off. |

Each payment shows its full history on request (for a payment in crypto: its steps, its screening and its decisions, and for one paid out in rupees the sale of the crypto and every payout sent, with the partners' references and what the payout network charged). Every decision needs a reason and is logged with the reviewer's
username and the time, exactly as through the API, because the page works only through the reviewer API.

The session token stays in the page's memory only: it is never saved in the browser, sent in an address or put in
a cookie, and reloading or closing the page signs you out. After 30 minutes without activity the session ends. The
page loads nothing from other sites, cannot be framed, and holds no data of its own.
`Gateway__Review__ConsoleEnabled=false` stops serving it. In production, consider making `/review` (and the
`/v1/review` API) reachable only from your internal network or a VPN.

### Merchant accounts

A merchant is kept in one of two places:

- **By the gateway itself.** A reviewer opens the account on the console, or through the API. A change counts at once, on every instance,
  and is kept in the merchant's history with who made it, when and why. The merchant makes its API keys and sets its webhook and its
  return address itself, on [a page of its own](#the-merchants-own-page).
- **In the settings** (`Gateway__ApiKeys__Clients__...`), as in [Run it locally](#run-it-locally). Such a merchant works as before: it is
  always active, is changed by changing the settings and restarting the API, and has no sign-in. The console and the reviewer's API show
  it and refuse to change it (`MERCHANT_KEPT_IN_SETTINGS`).

The two never share an ID. A new account cannot take the ID of a merchant in the settings, of one that ever was a merchant here, or a
reviewer's username (`MERCHANT_ID_TAKEN`), and the API does not start when its settings name a merchant the gateway already keeps.

**Set the key for secrets first.** The gateway has to read two things back that belong to a merchant: its authenticator key, to check a
code, and its webhook secret, to sign a notification. Both are kept encrypted (AES-256-GCM) with a key that is only in the gateway's own
settings, so a copy of the database alone does not give them away. The same key guards the PINs of [people with a wallet](docs/wallet.md):
a PIN has only six digits, and without the key whoever has the database could try them all. Make one:

```bash
openssl rand -base64 32
```

and set it on every instance:

```bash
export Gateway__Secrets__Key=<the key>
```

Keep it in your secret store, apart from the database and its backups. If it is lost, every merchant needs a new link to sign in and has
to set its webhook again, and everybody with a wallet has to choose a new PIN. Without a key no link can be made (`SECRETS_KEY_NOT_SET`)
and no PIN chosen (`PIN_UNAVAILABLE`). While everything is kept in memory (the default, for development) the gateway makes a temporary one
at each start, so there is nothing to set.

**To take on a merchant**, in the console's "Merchants" section:

1. **Open an account:** an ID (3 to 64 lowercase letters, digits and hyphens), the name customers will see, its own fees and payout
   schedule if it has any, and a reason.
2. **Make a sign-in link** and give it to the merchant yourself; the gateway sends no email to merchants. The link is shown once, works
   once, and stops working after 7 days or when a newer one is made. Until it is used, whoever has it can set up the merchant's sign-in,
   so send it where only the merchant reads it, and cancel it if it went astray.
3. **The merchant sends its business** on its own page. In the merchant's own name and with nothing found, it is verified at once.
   Otherwise the console asks you to approve or reject it ([Business checks](#business-checks)).
4. **Activate** the account when the merchant may take payments. The console offers that once the business is verified.

The same through the API, with the session token from `POST /v1/review/sign-in` (here in `token`). `fees` and `schedule` are the
merchant's own terms, and what is left out stays the gateway's rule:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/review/merchants \
  -H "Authorization: Bearer $token" -H "Content-Type: application/json" \
  -d '{"clientId":"globex-tea","name":"Globex Tea","fees":{"serviceFeeBasisPoints":80,"fixedFee":"3.00"},"schedule":{"mode":"Daily","cutOffUtc":"12:30","delayDays":1},"reason":"Agreement signed on 20 December."}'
```

```bash
curl -s -X POST http://127.0.0.1:5080/v1/review/merchants/globex-tea/invitation \
  -H "Authorization: Bearer $token" -H "Content-Type: application/json" -d '{"reason":"First sign-in."}'
```

When the business waits for a decision, `business` in `GET /v1/review/merchants/globex-tea` says what was found, and has the `checkId` that
the decision names:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/review/merchants/globex-tea/business/<checkId>/approve \
  -H "Authorization: Bearer $token" -H "Content-Type: application/json" -d '{"reason":"The longer name is on the agreement too."}'
```

```bash
curl -s -X POST http://127.0.0.1:5080/v1/review/merchants/globex-tea/activate \
  -H "Authorization: Bearer $token" -H "Content-Type: application/json" -d '{"reason":"Agreement signed and business verified."}'
```

What a merchant may do depends on its status:

| Status | Quotes, orders, payments in crypto | Add a wallet, a payout account or a key; set the webhook or return address | Sign in, send its business, read, refund, answer disputes; withdraw a wallet, an account, a key or an address |
|---|---|---|---|
| `Onboarding`: opened, not activated yet | no (`MERCHANT_NOT_ACTIVE`) | yes | yes |
| `Active` | yes | yes | yes |
| `Suspended` | no (`MERCHANT_NOT_ACTIVE`) | no (`MERCHANT_SUSPENDED`) | yes |

**When a merchant is suspended**, the checkout page of an order it made earlier says that the merchant cannot take payments and offers no
way to pay, and a customer's try is refused before any payment network is asked, so nothing is charged and nothing counts against the
customer's card. The page for a payment in crypto no longer shows the address. What had already begun goes on, and the merchant is paid
for it: a payment the customer had started, money sent to a payment's own bank account, and crypto sent for a payment made earlier.

**Terms.** `POST /v1/review/merchants/{clientId}/terms` takes both `fees` and `schedule`, which together replace the merchant's own terms;
an empty one, `{}`, means the gateway's rules. A field the gateway does not know is refused, so that a misspelled one cannot quietly
change what a merchant pays. New fees count for payments quoted from then on, and a new schedule for payments bought from then on.

**Limits.** `POST .../tier` puts a merchant on the higher limits (`Verified`; only with a verified business) or back on the ordinary ones
(`Standard`); see [Payment risk rules](#payment-risk-rules).

**A lost password or phone.** Make the merchant a link for a new sign-in. The sign-in it has goes on working until the new one is set, and
then its open sessions end. If somebody else may be using it, take the sign-in away first (`POST .../sign-in/remove`): every session ends
with its next request, and a link that is still open stops working. The merchant's API keys are not touched, so its shop goes on taking
payments; revoke a key that may have leaked too.

**What staff cannot do.** They see an API key's last four characters, who made it and when it was last used, and can revoke it
(`POST .../keys/{keyId}/revoke`), after which it stops working at once; they cannot make one. They see the site a merchant's
notifications go to (not the whole address, which may hold a password) and where its customers return to, and can take either away
(`POST .../webhook/remove`, `.../return-url/remove`); they cannot set one. They cannot send a business for a merchant either, or see the
whole number it sent. Everything they do needs a reason. The merchant is not told
the reason or who did it.

**To replace the key for secrets,** for example because it may have leaked:

1. Add the new key to the settings of every instance as `Gateway__Secrets__PreviousKeys__0`, and restart them. Now each can read it.
2. Swap the two: the new key as `Gateway__Secrets__Key`, the old one as `Gateway__Secrets__PreviousKeys__0`, and restart them. Each
   instance encrypts what is still under the old key again when it starts, and says in its log how much that was.
3. When all have restarted, take the old key out. If an instance then logs that it cannot read a secret, put the old key back and restart
   it once more before you take the key out.

Known limits: a merchant has one sign-in, not one for each of its people. Accounts cannot be closed, only suspended, and the list shows
every merchant at once. Whether a suspended merchant's money may be held is a question for your lawyer (compliance backlog A4).

### Business checks

A merchant that the gateway keeps takes no payments and gets no higher limits until its business is verified. It sends the number its
business is registered under on [its own page](#the-merchants-own-page); a verification company says what it knows about that number.
**All of this is simulated.** The company is a stand-in that knows eight published test businesses, and any other number is refused before
it goes anywhere (`TEST_BUSINESSES_ONLY`), so never enter a real one:

| Number to send | What the company says | What happens |
|---|---|---|
| `TESTBIZ0001` | Registered under the merchant's own name, nothing found | Verified at once |
| `TESTBIZ0002` | Registered under the merchant's name with more words added | A reviewer decides |
| `TESTBIZ0003` | Registered under another name | A reviewer decides |
| `TESTBIZ0004` | An owner holds a public office | A reviewer decides |
| `TESTBIZ0005` | Its address could not be confirmed | A reviewer decides |
| `TESTBIZ0006` | It, or an owner, is on a sanctions list | A reviewer can only reject it (`BUSINESS_BLOCKED`) |
| `TESTBIZ0007` | No such business | Refused (`BUSINESS_NOT_FOUND`); the merchant can try again |
| `TESTBIZ0008` | No answer | Try again later (`BUSINESS_CHECK_UNAVAILABLE`, 503); nothing is kept |

- **What needs a verified business:** activating the merchant, resuming it after it was suspended, and the higher limits
  (`BUSINESS_NOT_VERIFIED`). The database refuses the same. Verifying a business does not activate anything: a reviewer does that in a
  step of its own.
- **What a reviewer sees:** the name the business is registered under and how it compares with the merchant's, what was found, and the
  company's name and reference. Each decision needs a reason and names the check it is about, so that nobody decides about a business
  that has changed since they looked.
- **What the merchant sees:** the last four characters of the number, and `UnderReview`, `Verified` or `NotAccepted`. It is not told what
  was found, why a reviewer decided so, or who did.
- **Taking an approval back** (`.../business/{checkId}/revoke`) is for a merchant that is suspended or not active yet, and on the standard
  limits; otherwise it is refused (`MERCHANT_STILL_ACTIVE`, `MERCHANT_ON_HIGHER_LIMITS`).
- **Trying again.** After a rejection, or when an approval was taken back, the merchant can send its business again. It can do so 10 times
  in 24 hours (`TOO_MANY_BUSINESS_CHECKS`), and not while one waits or is verified.
- **What is kept:** a masked number such as `XXXX0001`, the registered name, what was found, the company's reference, and every decision
  with who made it, when and why. Not the whole number, and no papers: with a real company, those stay with it.
- **An email goes out** when a business has waited 18 hours for a reviewer (`Gateway__Alerts__ReviewWarnAfterHours`). It names the merchant
  and nothing about the business.

A merchant that was active, or on the higher limits, before this check existed stays so. Once it is suspended, it needs a verified business
to be resumed. Merchants in the settings are not checked by the gateway: checking them stays with you.

Known limits: nothing repeats a check later, for example when an owner appears on a sanctions list. Changing a merchant's name does not
check its business against the new one, and the gateway does not say when two merchants send the same business. The merchant is not told
of a decision; its page shows it. A real verification company often answers after minutes or days, not at once. Which checks a merchant
must pass, on whom, how often, and whether two people must approve are questions for your lawyer (compliance backlog A7).

### The merchant's own page

`/merchant`, at the address in `Gateway__Checkout__BaseUrl`, is where a merchant that the gateway keeps signs in, on a phone or a
computer. The first time it opens the link staff gave it:

1. It chooses a password of at least 12 characters.
2. It adds the account to an authenticator app: by the QR code, by the link when the app is on the same phone, or by typing the key.
3. It enters the code the app shows, and is signed in. The link does not work again.

From then on it signs in with its merchant ID, its password and a code. The page says when it last signed in and how many attempts
failed since, so that a merchant notices when somebody else is trying.

| On the page | What the merchant can do |
|---|---|
| Home | See what the gateway holds for it, what it owes, when the next payout is due, the disputes that wait for its answer and its latest payments. Before the first payment it says what is still missing. |
| Payments | See its orders and its payments in crypto in one list, newest first, and find one by its whole ID or by the customer's. |
| One payment | See its steps, how the customer paid, the fees, what the merchant gets and its refunds; [refund](#merchant-refunds) it, all or part; answer or accept its [dispute](#card-disputes). |
| Refunds, Disputes | See all of them. Disputes that wait for an answer come first, the nearest deadline on top. |
| Payouts | Add a wallet, a bank account or a UPI address to be paid on, or stop using one. New ones wait 24 hours, as [through the API](#payout-destinations). |
| Statement | Read the books of any days, up to a year at once: the balances at the start and the end, and every movement between them. |

Settings has the rest:

| Under Settings | What the merchant can do |
|---|---|
| Your business | Send the number its business is registered under, and see where the check stands. The sandbox lists the test businesses there. See [Business checks](#business-checks). |
| API keys | Make one, with a label, and revoke one, which stops it at once. A key is shown once, when it is made: the gateway keeps only its SHA-256 and its last four characters. At most five can be in use, so that a new one can be brought into use before the old one is revoked. |
| Notifications | Say where they are sent, change that, or stop them. The gateway makes the secret they are signed with and shows it once, when an address is first set; another address keeps the secret. "Make a new secret" replaces it, and the old one is not used again. |
| Where customers return to | Set or remove the address of the link back to the shop on the payment page. The payment's ID is added to it. |
| Your account | Read its limits, its fee and its payout schedule, which staff set. |

**Which addresses are taken.** Both must be `https`, with the name of a site and no user name or password in them (`INVALID_URL`). An
address for notifications is checked again at each delivery: the gateway looks the name up itself and connects only when it leads to the
public internet, so a merchant cannot make it call something that only the gateway can reach. Staff see `ADDRESS_NOT_PUBLIC` as the
reason of a delivery refused for that. To try notifications out against your own machine, set `Gateway__MerchantSettings__AllowLocalUrls=true`, which allows
`http://localhost:...`; the API refuses to start with it when `Gateway__Checkout__BaseUrl` is not this machine.

**Sign-in rules**, each a setting under `Gateway:MerchantSignIn`. They are the reviewers' rules with one difference: a wrong password
never pauses a merchant's sign-in. A merchant's ID is no secret, so anyone could otherwise keep the merchant out. Wrong passwords are
counted and shown to it, and wrong codes after the right password do pause.

| Setting | Starts at | What it is |
|---|---|---|
| `InvitationDays` | 7 | How long a link works (1 to 30) |
| `MaxFailedAttempts`, `LockoutMinutes` | 5, 15 | Wrong codes in a row, after the right password, before sign-in is paused, and for how long |
| `SignInAttemptsPerMinute` | 10 | Tries from one network address, for signing in and for using a link (then `TOO_MANY_ATTEMPTS`) |
| `SessionIdleMinutes`, `SessionMaxHours` | 30, 12 | When a session ends without use, and at the latest |

Checking a password takes the processor a moment on purpose. So that a flood of attempts cannot slow down payments, only half the
processors do it at once and 16 more attempts wait; anyone after that is asked to try again (`SIGN_IN_BUSY`, 503).

The same rules hold as on the reviewer console: the session is only in the page's memory and is never saved, so reloading or closing the
page signs the merchant out, and the page loads nothing from other sites.

**Through the API.** The page uses `/v1/account/...`, with the session token as the bearer token; see [API](#api). An API key is refused
there (403) and a session is refused on the payment endpoints, so neither can stand in for the other.

**Before something that cannot be taken back,** such as a refund, the answer to a dispute or giving up a wallet, the page says what will
happen and asks once more. When no clear answer comes to a refund, sending it again does not refund twice.

**What the page shows of a customer** is the ID the merchant gave, the amounts and where the payment stands. How they paid is shown without
who they are: `Visa ····1111`, or `a···@okbank` for a UPI address. The page keeps nothing in the browser, and what somebody looks for is not
put in the page's address.

**A suspended merchant** still sees everything, refunds customers, answers disputes and stops using a wallet, an account or a key. It cannot
add any of these (`MERCHANT_SUSPENDED`).

Known limits:

- Whoever is at a signed-in page can refund, change where the merchant is paid and make a key without entering a new code.
- The gateway does not keep whether a person on the page or the merchant's server made a refund, answered a dispute or changed a wallet.
- **A payment begun before a wallet is withdrawn is still paid out to it.** A bank account or UPI address that is withdrawn is never paid into
  again: a payout meant for it waits until staff send it to another of the merchant's accounts. The page says so where one is withdrawn.
- When a merchant wins a dispute after its amount was taken out of a payout, that amount counts against what the merchant owes next. It is not
  paid out by itself.
- A payment in crypto cannot be refunded. The list of disputes ends at the newest 200.
- There are no recovery codes: a merchant that loses its phone asks staff for a new link.
- The page does not say whether the merchant's notifications arrive.

### Payment risk rules

Before the payment network is asked, the gateway checks each payment a customer starts against limits you can change. The
first one that fails declines the payment: it is recorded as a declined attempt with the rule's own reason, the customer sees
a short message that does not give the limit away, and nothing is charged. The figures below are conservative placeholders;
your lawyer and accountant set the real ones, and none is a statement of what the law requires.

| Rule | Setting (`Gateway__Risk__...`) | Starts at |
|---|---|---|
| Currencies accepted | `AllowedCurrencies` | `INR` |
| Countries a card may have been issued in (ISO 3166 codes; a card whose country is not known is declined; UPI, netbanking and bank transfers are not checked) | `AllowedCardIssuerCountries` | `IN` |
| Most for one payment | `MaxPaymentAmount`; `VerifiedMaxPaymentAmount` | 25,000; 100,000 |
| Most a merchant may take or have in progress in 24 hours | `MerchantDailyLimit`; `VerifiedMerchantDailyLimit` | 100,000; 1,000,000 |
| Tries with one card or UPI address, across all merchants (not counted for netbanking or bank transfers: a bank is shared by all its customers, and a transfer names no one) | `MaxTriesPerInstrument` in `InstrumentWindowMinutes` | 5 in 60 minutes |
| Tries by one merchant's customers together | `MaxTriesPerMerchant` in `MerchantWindowMinutes` | 60 in 10 minutes |
| Merchants in the settings with the higher caps | `VerifiedMerchants`, merchant IDs separated by commas | nobody |

The higher caps are for merchants whose business was verified. A merchant the gateway keeps itself is put on them by a reviewer, once
its business is verified ([Business checks](#business-checks)). Name one that is kept in the settings in `VerifiedMerchants` when you have
checked it yourself. The settings are checked at startup (for example, a verified merchant's caps may not be lower than anyone else's). A refused
payment appears in the order's attempt history with one of these reasons: `CURRENCY_NOT_ACCEPTED`,
`CARD_COUNTRY_NOT_ACCEPTED`, `AMOUNT_ABOVE_LIMIT`, `MERCHANT_DAILY_LIMIT`, `INSTRUMENT_VELOCITY_LIMIT` or
`MERCHANT_VELOCITY_LIMIT`. The country of the bank that issued each card, as the card network reports it, is kept with the
attempt. The sandbox has two test cards issued abroad, `4000 0082 6000 0000` (United Kingdom) and `4000 0084 0000 0001`
(United States); the other test cards count as issued in India.

Some payments that go through still wait for a person before the merchant is settled: the money is taken and booked, and the
order waits in the reviewer console's held payments, with the reason, like a payment the compliance screening held. These
rules apply to payments taken by the gateway's own processor:

| A payment taken is held when | Setting (`Gateway__Risk__...`) | Starts at |
|---|---|---|
| It is large (`RISK_LARGE_PAYMENT`) | `HoldPaymentsFromAmount`; `VerifiedHoldPaymentsFromAmount` | from 20,000; from 75,000 |
| Its card or UPI address was declined, or failed the bank's check, several times in the hour before, with any merchant (`RISK_AFTER_DECLINES`; a customer refusing their own UPI request does not count; not applied to netbanking or bank transfers) | `HoldAfterDeclines`, within `InstrumentWindowMinutes` | 2 |

A reviewer approves such a payment (the merchant is then settled), rejects it as any held payment, or, when only these rules
held it, refunds it to the customer at once without a report (`POST /v1/review/orders/{id}/refund`, or "Refund the customer"
in the console). The merchant sees it as on hold, never why, then as settled or refunded; the alerts for held payments cover
it too.

### Email alerts

The gateway can email you when something needs a person, so the console does not have to be watched. Every 5 minutes
it checks for:

| Problem | When |
|---|---|
| A held payment waiting for a decision | After 18 hours (`ReviewWarnAfterHours`), and again, marked URGENT, when its 24-hour limit passes. |
| A new settlement wallet waiting for review | After 18 hours. |
| A merchant's business waiting for a reviewer | After 18 hours: the merchant can neither take payments nor send another business until someone decides. |
| The passport and visa of somebody with a wallet, if the check found something | After 18 hours. When nothing was found they wait until the person comes and shows them, however long that takes, and are never reported. The email names the wallet by a short ID, never the person, their papers or that something was found. |
| A payment stuck between the payment network and its order | URGENT, once it has been stuck for 30 minutes (`StuckPaymentAfterMinutes`): approved but not captured, or captured but not recorded on its order. The gateway's own sweep keeps trying meanwhile. A bank transfer that is approved but not captured is reported by its money instead, below. |
| A card or UPI order whose merchant has not been paid | URGENT, once the order's crypto is bought and the merchant fell due to be paid 30 minutes ago (`StuckPaymentAfterMinutes`) but has not been: the gateway's sweep sends within seconds, so the custody partner or the database may be down, or the merchant has no wallet the crypto can go to. An order only waiting for its due time, on a daily payout schedule, is never reported however long that is. The email names a short order ID and the merchant, never the amount or the customer. The gateway keeps trying. |
| A payment in crypto held for a person | The same as a held payment above: after 18 hours, and URGENT once its 24-hour limit passes. |
| A payment in crypto the gateway cannot move on | URGENT, once it has been stuck for 30 minutes (`StuckPaymentAfterMinutes`): the customer's crypto was received but cannot be screened, the payment was approved but the merchant has not been paid, or a refund has not gone out. A refund worth no more than what the network charges to send it is a warning instead (nothing is sent until a person decides). |
| A transfer in crypto that does not confirm | A warning, once the customer's transfer, or the payout to the merchant, still lacks its blocks 2 hours after it was seen or sent (`DepositUnconfirmedAfterMinutes`): it may have been dropped or replaced on the network. |
| A payout of rupees waiting for a person | A warning at once (nobody else will decide it), URGENT once it has waited past the 24-hour review limit: the merchant withdrew the account it was for (the alert says whether the merchant has another), or it failed in a way the gateway will not retry (the bank sent it back, a limit, or no attempts left). |
| A payout of rupees the gateway cannot send | URGENT, once a sold payment has not been paid out for 30 minutes (`StuckPaymentAfterMinutes`), or a failed payout has not been sent again 30 minutes after its retry was due: the payout network may be unreachable. Such a send uses up no attempt, so it would never reach a person by itself. The gateway keeps trying. Do not pay the merchant by hand: the network may have taken the payout, with only its answer lost. |
| A payout of rupees never confirmed | A warning, once the payout network has not confirmed a payout 2 hours after it was sent (`RupeePayoutUnconfirmedAfterMinutes`): check it with the payout partner by its reference. |
| A card dispute the merchant has not answered | A warning, once the merchant has 48 hours or less left to answer (`DisputeDeadlineWarnHours`): a dispute left unanswered is lost, so a person may ask the merchant. |
| A card dispute left open past its deadline | URGENT, once it is still open 30 minutes after its deadline (`StuckPaymentAfterMinutes`): the gateway closes such a dispute within seconds, so check that the gateway is running. |
| Money that arrived by bank transfer and is not finished with | URGENT, once it has not been matched to a payment, or the payment it pays has not been completed, 30 minutes after the gateway recorded it (`StuckPaymentAfterMinutes`): a customer has paid and nothing has come of it. A warning, once money that pays nothing has waited 60 minutes (`RefundPendingAfterMinutes`) to be sent back. The email names the merchant and short IDs, never the sender or the amount. |
| Money between somebody's card and their wallet | URGENT, once it has been stuck for 30 minutes (`StuckPaymentAfterMinutes`) on its way in: the bank agreed and the money cannot be taken, or it was taken and is not in the wallet. A warning, once money that goes back to a card has waited 60 minutes (`RefundPendingAfterMinutes`). The gateway keeps trying. The email names the wallet by a short ID, never the person, the card or the amount. |
| A refund the payment network has not confirmed | A warning, once it has waited 60 minutes since the merchant asked for it (`RefundPendingAfterMinutes`): the gateway keeps sending it, but the network may be down or keep refusing it, and the customer is waiting for the money. |
| A merchant that owes the gateway money and has nothing to take it from | A warning, once the merchant has owed for 7 days (`MerchantOwesAfterDays`) and none of its payments is waiting to be paid out, so no settlement will take what it owes. The email names the merchant and the days, never the amount: the reviewer's list of merchants that owe has what each owes and since when. |
| An approval the gateway gave up on | URGENT, for 7 days (`LapsedApprovalReportDays`) after the gateway gave up (24 hours after the approval): the customer may have been debited, so check the payment network's own report. |
| A reconciliation difference | As soon as a run finds one; URGENT when the provider reports money the books do not have. |
| A merchant notification the gateway gave up on | Within the last day. |
| A failed database backup, or none for 26 hours | URGENT (container setup only, where backups are recorded). |

An email is sent when a new problem appears or one gets worse, again after 12 hours while problems stay open
(`RemindAfterHours`), and once with "All clear" when everything is resolved. Emails name orders by their first eight
characters and merchants by ID, never customers, and link to the reviewer console. With several instances, one checks
at a time, and what was sent is recorded, so a restart does not repeat it.

The reviewer console shows the same problems live, the backup history and the emails sent (README, Reviewer console).

Alerts are off until you name who receives them and the mail server that sends them (any provider's SMTP settings;
port 587 uses STARTTLS). In the container setup, put these in `gateway.env`:

```bash
Gateway__Alerts__To=you@example.com
Gateway__Alerts__From=gateway-alerts@example.com
Gateway__Alerts__Smtp__Host=smtp.example.com
Gateway__Alerts__Smtp__Username=<from your email provider>
Gateway__Alerts__Smtp__Password=<from your email provider>
```

Several addresses are separated by commas. How long things may wait is also a setting: `Gateway__Alerts__ReviewWarnAfterHours` (18), `Gateway__Alerts__StuckPaymentAfterMinutes` (30, from 5 to 1440), `Gateway__Alerts__LapsedApprovalReportDays` (7, from 1 to 90), `Gateway__Alerts__DepositUnconfirmedAfterMinutes` (120, from 10 to 1440), `Gateway__Alerts__RupeePayoutUnconfirmedAfterMinutes` (120, from 10 to 1440), `Gateway__Alerts__DisputeDeadlineWarnHours` (48, from 1 to 168), `Gateway__Alerts__RefundPendingAfterMinutes` (60, from 10 to 1440), `Gateway__Alerts__MerchantOwesAfterDays` (7, from 1 to 365) and `Gateway__Alerts__RemindAfterHours` (12). The settings are checked at startup; unencrypted SMTP is accepted only for
a mail server on the same machine. If an email cannot be sent, the next check tries again.

### Merchant webhooks

A merchant is notified of status changes at an address of its own. One that the gateway keeps sets the address on
[its page](#the-merchants-own-page) and is shown the signing secret there. For a merchant in the settings, give its client a webhook URL
and a signing secret. Generate the secret yourself (for example `openssl rand -hex 32`), share it with the merchant privately, and supply
it through an environment variable or secret store, never a committed file:

```bash
export Gateway__ApiKeys__Clients__0__WebhookUrl=https://merchant.example/gateway-events
export Gateway__ApiKeys__Clients__0__WebhookSecret=<at least 32 random characters>
```

This URL must be HTTPS (plain HTTP is accepted only for `localhost`, for testing). Each notification is a
`POST` with two headers, `X-Gateway-Event-Id` and `X-Gateway-Signature` (`t=<unix seconds>,v1=<hex>`), and a
JSON body:

```json
{
  "id": "0d9a2c6e-5f4b-4e8a-9c1d-2b7e8f3a6c51",
  "type": "order.status_changed",
  "createdAt": "2026-11-24T12:01:00+00:00",
  "data": {
    "orderId": "8d5ec9aa-c585-4c92-a010-94b991bf4394",
    "sequence": 2,
    "status": "FiatReceived",
    "previousStatus": "AwaitingFiatPayment",
    "reason": "FIAT_CAPTURED",
    "occurredAt": "2026-11-24T12:01:00+00:00"
  }
}
```

`sequence` numbers the order's steps as the merchant sees them, matching `GET /v1/orders/{id}`. Compliance
steps appear only as `OnHold`.

Every change to a merchant's settlement wallets is notified too, as `settlement_wallet.status_changed`, so a
merchant learns of a wallet it did not register while it is still cooling off and can disable it:

```json
{
  "id": "5b1f0d0e-2f7c-4d8e-9a43-6f0c1e2d3b4a",
  "type": "settlement_wallet.status_changed",
  "createdAt": "2026-11-25T06:00:00+00:00",
  "data": {
    "walletId": "ec05e0b7-9655-4c26-8d3d-a70a427c2437",
    "network": "polygon",
    "address": "0x1111111111111111111111111111111111111111",
    "label": "Treasury",
    "status": "CoolingOff",
    "usableFrom": "2026-11-26T06:00:00+00:00",
    "sequence": 1,
    "occurredAt": "2026-11-25T06:00:00+00:00"
  }
}
```

Wallet notifications carry the merchant's statuses only, never screening results or a reviewer's reasons.

Changes to a merchant's payout destinations (a bank account or UPI address it is paid into in rupees) are notified the same
way, as `payout_destination.status_changed`, with the masked form of the destination and never the account number, the name
the bank holds, a reviewer's reasons or any screening:

```json
{
  "id": "0f6b2c1e-4a85-4f0e-b7d2-8e53a1c9d6f4",
  "type": "payout_destination.status_changed",
  "createdAt": "2026-12-01T06:00:00+00:00",
  "data": {
    "destinationId": "3d7f9a52-6b1e-4c80-9f4a-2e8b5c7d1a63",
    "kind": "BankAccount",
    "display": "Test Bank XXXX0001",
    "label": "Main account",
    "status": "CoolingOff",
    "usableFrom": "2026-12-02T06:00:00+00:00",
    "sequence": 1,
    "occurredAt": "2026-12-01T06:00:00+00:00"
  }
}
```

Payments in crypto are notified as `crypto_payment.status_changed`, with the same fields as orders (`paymentId` in place of
`orderId`). A merchant paid in rupees also sees `Sold`, `PayoutInitiated`, `PayoutFailed` (with its reason) and `Completed`;
the payout's bank reference is in `GET /v1/crypto-payments/{id}`, never in a notification.

Merchants' refunds are notified as `refund.status_changed`, one notification for each step: `Pending` when the refund is
recorded, then `Succeeded` when the payment network has returned the money. Each carries `refundId`, `orderId`, `sequence`,
`status`, `previousStatus`, `amount`, `currency` and `occurredAt`; the merchant's reason is never in a notification.

Card disputes are notified as `dispute.status_changed`, one notification for each step: `Open` when the card network opens the
dispute and takes the money back, `UnderReview` once the merchant has answered, then `Won` or `Lost`. Each carries `disputeId`,
`orderId`, `sequence`, `status`, `previousStatus`, `amount`, `currency`, `reason`, `cause` (why it moved: `DISPUTE_OPENED`,
`EVIDENCE_SUBMITTED`, `DISPUTE_ACCEPTED`, `DEADLINE_PASSED`, `NETWORK_RULED_FOR_MERCHANT` or `NETWORK_RULED_AGAINST_MERCHANT`),
`respondBy` (the network's deadline for the merchant's answer) and `occurredAt`. The merchant's own answer is never in a
notification.

Any 2xx answer counts as delivered; redirects are not followed. Delivery is
at least once, so the merchant should ignore an `id` it has already processed. The merchant verifies the
signature over the raw body before parsing it, for example in Python:

```python
import hashlib, hmac, time

def verify(secret: str, header: str, raw_body: bytes, tolerance_seconds: int = 300) -> bool:
    parts = [part.split("=", 1) for part in header.split(",") if "=" in part]
    timestamp = next((int(value) for key, value in parts if key == "t" and value.isdigit()), None)
    if timestamp is None or abs(time.time() - timestamp) > tolerance_seconds:
        return False
    expected = hmac.new(secret.encode(), f"{timestamp}.".encode() + raw_body, hashlib.sha256).hexdigest()
    return any(key == "v1" and hmac.compare_digest(expected, value) for key, value in parts)
```

A failed delivery is retried after 30 seconds, then 1, 2, 4, 8, 16 and 32 minutes, then hourly, up to 10
attempts (about 3 hours), after which it is recorded as given up. A later notification for the same order or
wallet waits until the earlier one is delivered or given up. A reviewer can send a given-up notification again from
the console (or `POST /v1/review/webhooks/{eventId}/retry`), for example once the merchant has fixed its endpoint.
It gets one more attempt and keeps its original `id`, so a merchant that did receive it after all can discard the
copy. It may arrive after later notifications for the same order or wallet; `sequence` says where it belongs. These and other settings are under `Gateway:Webhooks`
(`MaxAttempts`, `BaseRetrySeconds`, `MaxRetrySeconds`, `SendTimeoutSeconds`, `LeaseSeconds`, `BatchSize`,
`IntervalSeconds`, `Enabled`). Notifications claimed together are sent side by side, so a slow address holds up nobody else's;
`LeaseSeconds` must be at least 30 more than `SendTimeoutSeconds`, or the API does not start.

### Payment processor

The gateway collects rupees with its own payment processor. In the sandbox it uses four simulated networks, one for
cards, one for UPI, one for netbanking and one for bank transfers, which accept **test instruments only**: any other card
number, even one that passes the checksum, is refused, and nothing typed is stored or logged (an attempt keeps only the
brand and last four digits, the UPI address, or, for netbanking, the bank's name: a bank login is typed only at the
customer's own bank, and here nothing is typed at all). Every try to pay an order is kept as a payment attempt with its
full history, and an order can have only one captured payment. Wherever this README says a card or UPI payment or order,
a netbanking or bank transfer one is the same: it is refunded, settled and booked in the same way. The exceptions are
said where they apply: disputes are for cards only, and the rules that count tries or declines of one card or address
do not apply to a bank, whose name is shared by all its customers, or to a bank transfer, which names no one.

`Gateway:Fiat:Provider` chooses who collects: `Processor` (the default) or `SandboxPartner`, the earlier simulated
partner that reports payments by webhook (kept for its tests). The settings under `Gateway:Processor` are all checked
at startup:

| Setting | Default | Meaning |
|---|---|---|
| `AttemptWindowMinutes` | 10 | How long a customer has to finish one attempt; never longer than the order's own deadline |
| `TransferWindowMinutes` | 30 | How long a customer has to send the money for a bank transfer (it is sent from their own bank, so it takes longer); never longer than the order's own deadline |
| `AuthenticationTries` | 3 | Tries to answer the bank's check |
| `MaxAttemptsPerOrder` | 10 | Attempts one order may have, however they end |
| `StuckAfterSeconds` | 120 | How long an approved payment may wait before the background sweep captures it |
| `AuthorizationLapseHours` | 24 | After this long, an approval that cannot be captured is given up and flagged (never a bank transfer: its money has already arrived, so the gateway keeps trying) |
| `SweepBatchSize` | 100 | The most items one sweep handles |

The sweep runs with the other background work (`Gateway:Processing`). It reads the bank's feed of money received for bank
transfers (keeping each credit once, paying the payment it was sent to, and holding and sending back what fits nothing),
ends attempts that ran out of time, captures approved payments and records captured payments on their orders. A bank
transfer is paid by money reaching the bank in time, and is dated when it did, even if the sweep sees it later.

In the sandbox, `POST /v1/sandbox/orders/{id}/pay` pays an order through the processor with the test UPI address that is
always approved, and `POST /v1/sandbox/orders/{id}/bank-transfer` plays the customer's bank: it sends a transfer for the
order (to the account of its latest bank transfer payment, making one first if it has none), has the gateway read it at
once and answers with what became of the money:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/orders/<orderId>/bank-transfer -H "Authorization: Bearer $key"
```

Its optional `amount` (the order's by default) and `network` (`Imps`, `Neft` or `Rtgs`; IMPS by default, RTGS above
₹5,00,000) let a wrong amount, a second transfer or late money be tried; NEFT is credited only at the next half hour.
Each call sends money again, as it would at a bank. A wrong-amount or late card or UPI payment can only be simulated
with `SandboxPartner`.

### Merchant fees

Every merchant is quoted with the gateway's fee rules (`Gateway__Pricing__...`: a 1.5% service fee, 18% GST on the fee, a 0.5%
spread). A merchant can be given its own terms instead: by a reviewer for a merchant the gateway keeps itself
([Merchant accounts](#merchant-accounts)), or beside its other settings, as below. A merchant can read its terms and cannot change
them:

```bash
curl -s http://127.0.0.1:5080/v1/pricing -H "Authorization: Bearer $key"
```

```bash
export Gateway__ApiKeys__Clients__0__Fees__ServiceFeeBasisPoints=100   # 1.00% in place of the gateway's 1.50%
export Gateway__ApiKeys__Clients__0__Fees__FixedFee=2.00                # rupees added to a payment priced in rupees
export Gateway__ApiKeys__Clients__0__Fees__MinimumFee=5.00              # the least the whole fee may be, in rupees
```

| Setting (`Gateway__ApiKeys__Clients__N__Fees__...`) | Meaning |
|---|---|
| `ServiceFeeBasisPoints` | The merchant's percentage in place of the gateway's (100 is 1%; 0 to 9,999) |
| `FixedFee` | Rupees added to the percentage fee on a payment priced in rupees (0 to 10,000, two decimals at most) |
| `MinimumFee` | The least the whole fee may be, in rupees, on a payment priced in rupees (0 to 10,000, two decimals at most) |

Each one is optional and replaces only its own part of the gateway's rules, so one left out stays as the gateway has it, and `0`
is a real choice (no percentage at all). The gateway's own rules can carry a fixed and a minimum fee too
(`Gateway__Pricing__FixedServiceFee` and `Gateway__Pricing__MinimumServiceFee`, both 0 to start); a merchant's replace them.

The fee is the percentage of the payment, rounded up to the smallest unit, plus the fixed fee, and never less than the minimum.
GST is charged at the gateway's rate on the whole fee, on top of it, so the figures still add up: paid = fee + GST + converted.
The fixed and the minimum fee are in rupees: a payment in crypto priced in rupees converts them into the stablecoin at the
quote's market rate (rounded up), and a payment priced in another currency pays the percentage only. A payment that cannot
cover its own fee is refused with `AMOUNT_TOO_SMALL`. For example, at 1.00% plus ₹2.00, a payment of ₹10,000 pays a fee of
₹102.00 and ₹18.36 of GST.

The terms are checked when the API starts: a figure out of range stops it, naming the merchant and the setting. A quote keeps
the terms it was made with, and its pricing version is the gateway's with the merchant's name added (`sandbox-2/acme`), so a
payment can always be traced to the rules that priced it. Fees apply when a quote is made; payments already quoted keep theirs.
Every figure here is a placeholder: the fees a merchant pays belong in its agreement (your lawyer), and the GST on the whole
fee, a fixed fee included, is for your accountant (compliance backlog D2).

### Your balance and statement

A merchant reads what the gateway is holding for it, what it owes the gateway, and a statement of both. The figures are worked
out from the ledger's own entries when they are asked for, and nothing is stored beside them, so they cannot disagree with the
books:

```bash
curl -s http://127.0.0.1:5080/v1/balance -H "Authorization: Bearer $key"
```

```bash
curl -s "http://127.0.0.1:5080/v1/statement?from=2026-12-01&to=2026-12-31" -H "Authorization: Bearer $key"
```

`GET /v1/balance` answers with `asOf` and two lists, each with one amount for every currency or crypto asset that is not zero
(an empty list means nothing):

- `waitingToSettle`: what the gateway owes the merchant and has not sent yet. On the standard schedule a payment is sent the
  moment its crypto is bought, so this is only the seconds in between, or, for a merchant paid in rupees, the time until the bank
  confirms the payout. On a `Daily` schedule ([Payout schedule](#payout-schedule)) it lasts until the payment falls due.
- `owedToGateway`: refunds the gateway paid customers after the merchant had been paid, and disputed payments the card network
  took back, less what the merchant won back. A merchant that owes nothing sees an empty list. An amount below zero is what the
  gateway owes the merchant instead (see [What a merchant owes the gateway](#what-a-merchant-owes-the-gateway)).
- `nextSettlementAt`: when the merchant is next due to be paid, which is the earliest `settlementDueAt` among its card, UPI and
  stablecoin payments still waiting for their day; `null` when none waits. A time that has already passed means a payment is due
  and is being sent. It is read from the payments themselves, beside the ledger, so for a moment around a payout it can disagree
  with `waitingToSettle`.

`GET /v1/statement` covers the days `from` to `to` (`yyyy-MM-dd`, both included, in India time like the daily report; the last
30 days ending today unless asked, at most 366 days). `from` after `to`, or a longer period, is refused with `INVALID_PERIOD`,
and a day that is not a date with `INVALID_DAY`. It answers with the `opening` and `closing` balances (the same two lists as
above, at the start of `from` and at the end of `to`), the `totals` of the whole period by `type` and asset with a `count`, and
the `movements`, oldest first: `limit` of them (100 unless asked, 1 to 500) after the first `skip`, with `movementCount` for how
many there are in the period and `hasMore` for whether another page follows. The opening balance plus the movements always makes
the closing balance, and the totals cover every page.

Each movement has its `type`, `asset` and `amount` (never negative: the type says which way it moves), `at`, the `orderId` it
belongs to (the order or the payment in crypto) and the `entryId` and `kind` of the ledger entry it comes from, so it can be found
in `GET /v1/orders/{id}/ledger`:

| `type` | What it is |
|---|---|
| `SettlementDue` | The gateway now owes the merchant this: a payment converted for it, after the fee and the GST. |
| `SettlementSent` | The amount owed was sent. For a payment settled in crypto the network's charge is kept out of what arrives (`NetworkFee`). |
| `ServiceFee` | The gateway's fee for a payment. |
| `Gst` | The GST charged on that fee. |
| `NetworkFee` | What the network charged to send the settlement, kept out of it; for a merchant paid in rupees, the payout network's charge. |
| `Refund` | A refund the gateway paid the customer after the merchant had been paid. The merchant owes it. |
| `Chargeback` | A disputed payment the card network took back. The merchant owes it. |
| `ChargebackReversed` | The card network gave a disputed payment back because the merchant won. The merchant no longer owes it. |
| `SettlementSetOff` | Part or all of a settlement kept back to repay what the merchant owed, in the settlement's own crypto. It leaves what is waiting to settle without being sent. |
| `OwedRepaid` | What the merchant owed, repaid out of one of its settlements. The merchant no longer owes it. |
| `Other` | A line on the merchant's accounts that none of the above explains. It is shown, never hidden, so the balances always add up. |

A merchant's lines are found through the payment they belong to: every journal entry belongs to a payment and every payment to a
merchant, so the entry tells which merchant it is for, and the ledger itself did not change. Five accounts are the merchant's
(what the gateway owes it, what it owes the gateway, the service fee, the GST and the network fee); the gateway's spread and
its exchange gain or loss are the gateway's own and are not shown. The reviewer's `GET /v1/review/ledger/balances`
now also says whether every entry that touches one of those accounts belongs to a merchant (`merchantsAddUp`), and lists the
ones that do not (`unattributedEntries`); the console shows it as its "Merchants' books" tile.

Known limits: a payment in crypto settled in stablecoins (M8) that was sent before the payout schedule existed shows its fee, GST
and network fee but no `SettlementDue` or `SettlementSent`, because it was sent in one step with nothing owed in between; the fee the
gateway keeps from a customer's refund of a payment in crypto is shown as `Other`, because it is not the merchant's network fee;
what a merchant owes is taken out of its card and UPI settlements and out of payments made in stablecoins ([What a merchant owes](#what-a-merchant-owes-the-gateway)), but not out of payments paid out in rupees; and a statement
reads all of a merchant's entries to work out its opening balance, which is right for the sandbox and wants a stored balance
before a merchant has many thousands of payments. What "waiting to settle" and "owed" mean in the merchant agreement, and when
the gateway may hold or set off a merchant's money, are for your lawyer (compliance backlog A4); how chargebacks and their
reversals are shown in the books is for your accountant (D8).

### Payout schedule

A merchant is paid on a schedule. By default it is paid at once, as before: the stablecoins are bought and sent in the same
moment. A schedule can instead pay once a day. It is set for the gateway, and a merchant can be given its own: by a reviewer for a
merchant the gateway keeps itself ([Merchant accounts](#merchant-accounts)), or beside its other settings, as below. A merchant can
read its schedule and cannot change it:

```bash
curl -s http://127.0.0.1:5080/v1/settlement/schedule -H "Authorization: Bearer $key"
```

```json
{ "mode": "Daily", "cutOffUtc": "18:00", "delayDays": 1, "customTerms": false }
```

`customTerms` says whether the merchant has any part of its schedule of its own. For `Immediate`, `cutOffUtc` and `delayDays` are
`null`. To try it, set the gateway's schedule, and one merchant's if you like, before starting the API:

```bash
export Gateway__Settlement__Schedule__Mode=Daily        # for every merchant with no schedule of its own
export Gateway__Settlement__Schedule__CutOff=18:00      # UTC: 18:00 UTC is 23:30 in India
export Gateway__Settlement__Schedule__DelayDays=1
export Gateway__ApiKeys__Clients__0__SettlementSchedule__DelayDays=3   # this merchant waits three days
```

| Setting (`Gateway__Settlement__Schedule__...`, or `Gateway__ApiKeys__Clients__N__SettlementSchedule__...` for a merchant) | Default | Meaning |
|---|---|---|
| `Mode` | `Immediate` | `Immediate` pays the moment the stablecoins are bought; `Daily` pays on a daily cycle |
| `CutOff` | `00:00` | With `Daily`: the time of day in UTC that payments are counted up to, written `HH:mm` (`12:30`; not `9:30` or `12:30:15`) |
| `DelayDays` | `0` | With `Daily`: whole days after the cut-off that a payment is paid, 0 to 30 |

Each one is optional and replaces only its own part of what is above it, so a merchant can change the delay alone, one left out
stays as the gateway has it, and `0` is a real choice (no delay). The settings are checked when the API starts: a mode that is
no mode, a cut-off that is not `HH:mm`, or a delay outside 0 to 30 stops it, naming the setting and, for a merchant, the merchant.

**When a payment falls due.** A payment whose stablecoins were bought up to the cut-off is paid at that cut-off plus the delay,
and one bought after it a day later; one bought at exactly the cut-off counts for that day. With a cut-off of 18:00 and a delay of
1 day, a payment bought at 12:00 on the 24th falls due at 18:00 on the 25th, and one bought at 19:00 on the 24th at 18:00 on the
26th. Days are calendar days in UTC: there is no bank-holiday calendar, so a payment can fall due on a day the banks are shut.

**What happens while it waits.** The time is fixed once and never changes, so a change of the merchant's schedule affects only
payments bought after it. It is on the payment as `settlementDueAt`:

- A card or UPI order gets it when its crypto is bought. Until then the order shows `CryptoPurchased`, and the sweep leaves it
  alone; at the time it sends the crypto and the order completes as before. An order bought before schedules existed has no
  time and is paid at once. Because the merchant has not been paid yet, such an order cannot be refunded by the merchant or
  disputed yet (compliance backlog A16).
- A payment in a stablecoin gets it when the gateway first finds it ready to settle, after screening and any review, so
  `settlementDueAt` is `null` until then. Until its time it shows `ReadyToSettle`. One paid out in rupees is not scheduled: it is
  sold and paid out as before, and its `settlementDueAt` stays `null`.
- The books show the money as waiting to settle from the start (`SettlementDue` in the statement): for a card or UPI payment
  from the purchase, and for a stablecoin payment in an entry of its own (`CRYPTO_SETTLEMENT_DUE`) from the moment its time is
  fixed, followed by `CRYPTO_SENT` when it is paid. `GET /v1/balance` shows it as `waitingToSettle` and says when the merchant
  is next paid (`nextSettlementAt`).
- A payment in a stablecoin waiting for its day is not a stuck payment: the alert for a merchant that has not been paid counts
  from the day the payment fell due, not from its approval. A card or UPI order that is late is reported by its own alert
  (README, Email alerts): its wait is counted from the day it fell due, too.

The database holds the rules whatever the code does: the time is set once, with the purchase or the approval, and never changes;
it is kept only on a payment whose history shows the purchase or the approval, and is not before it; and the step that sends is
dated no earlier than it, and for a stablecoin payment needs a time (migrations 027 and 028; refusals `OR003` to `OR008`).

Known limits: the cut-off is in UTC, so 18:00 UTC is 23:30 in India, and nothing knows bank holidays; every sweep re-reads the
payments that are waiting, which is fine for the sandbox and wants a "due by" filter before there are many; a payment waiting for
its day belongs to the merchant's balance but is not yet paid, and what that means in the merchant agreement and when the gateway
may hold a merchant's money is for your lawyer (compliance backlog A4); how held amounts are shown in the books is for your
accountant (D8).

### Merchant refunds

Once a merchant has been paid for an order (its status is `Completed`), it can refund all or part of the payment:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/orders/<orderId>/refunds \
  -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amount":"2500.00","currency":"INR","reason":"Item returned by the customer."}'
```

A payment can be refunded in several parts, as long as together they come to no more than was taken. The gateway's
processor returns the money over the network it came by at once, and the merchant owes it to the gateway from
then on, and it is taken out of the merchant's next card or UPI settlement, or out of its next payment made in a stablecoin, whichever falls due first. The answer is the refund, `Succeeded` with the
time the network returned the money. If the network cannot be reached, the refund is kept as `Pending` and the background
sweep sends it later; it is always sent under its own identifier, so the customer is never paid twice. The same request
sent again with the same `Idempotency-Key` gets the first answer and refunds nothing more.

| Setting (`Gateway__Refunds__...`) | Default | Meaning |
|---|---|---|
| `WindowDays` | 180 | How many days after a payment was taken it may still be refunded (1 to 540) |
| `MaxOwedByMerchant` | 50000 | The most one merchant may owe the gateway at a time, in rupees, for refunds it paid, card disputes the network took back (until the merchant wins) and refunds still waiting for the network (more than 0, at most 10,000,000, two decimals at most) |

Both are checked at startup and are placeholders for your lawyer and accountant (compliance backlog A14 and A15). A refund
that breaks a rule is refused with `422` and its own code: `REFUND_NOT_ALLOWED` (the merchant has not been paid for the order
yet; until then the gateway itself refunds an order that does not complete), `REFUND_NOT_SUPPORTED` (the earlier simulated
partner took the payment), `REFUND_CURRENCY_MISMATCH`, `REFUND_WINDOW_CLOSED`, `REFUND_EXCEEDS_PAYMENT` (the message says how
much is left), `MERCHANT_REFUND_LIMIT`, `AMOUNT_PRECISION`, or `REASON_REQUIRED` and `INVALID_REASON` (a reason is plain text
of up to 500 characters and may never hold a card number). The books show each refund as money the merchant owes, paid out
of the processor's clearing account (`FIAT_REFUNDED`), and the processor's daily report lists it at the time the network
returned the money, so the daily reconciliation matches it. In the sandbox the simulated networks forget payments when the
API restarts. The card network then takes the gateway's word for what was paid, so a refund to a card still goes through; one of a
payment by UPI, netbanking or bank transfer stays `Pending` and is tried again, and logged, on every sweep.

### Card disputes

When a customer's bank disputes a card payment (a chargeback), the card network takes the disputed amount back from the
gateway's processor at once and tells the gateway, with its own case reference, the amount, a reason and its deadline for
the merchant's answer (7 days in the sandbox). The gateway finds the payment by the reference the network gave when it
approved it, records the dispute as `Open`, books the amount as money the merchant owes (`CHARGEBACK`, paid out of the
processor's clearing account) and notifies the merchant. The processor's daily report lists the chargeback on the day the
network opened the dispute, so the daily reconciliation matches it.

What happens next depends on the merchant and on the network:

| What happens | The dispute becomes | The books |
|---|---|---|
| The merchant answers, once, before the deadline | `UnderReview`; the network rules | Nothing yet. |
| The network rules for the merchant (only on a dispute the merchant answered) | `Won` | The disputed amount goes back to the processor, so the merchant no longer owes it (`CHARGEBACK_REVERSED`); the daily report lists it on the day the network ruled. |
| The network rules against the merchant (at any time while it is going) | `Lost` | Nothing more: the merchant keeps owing the amount. |
| The merchant accepts it | `Lost`, at once | Nothing more. |
| The merchant does nothing | `Lost` once the deadline passes: the gateway's worker closes it by itself, within seconds | Nothing more. |

Every step is notified to the merchant by webhook (`dispute.status_changed`, above). The merchant answers in its own words
(plain text, at most 5,000 characters, never a card number) or accepts it:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/disputes/<disputeId>/evidence \
  -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
  -d '{"text":"Delivered on 12 February; the courier signed for it."}'
```

```bash
curl -s -X POST http://127.0.0.1:5080/v1/disputes/<disputeId>/accept -H "Authorization: Bearer $key"
```

An answer is final: the same answer sent again returns the dispute as it is, a different one is refused
(`DISPUTE_ALREADY_ANSWERED`), and accepting again changes nothing. Other refusals are `422` with their code:
`EVIDENCE_REQUIRED` (nothing, or over 5,000 characters), `INVALID_EVIDENCE` (a card number), `DISPUTE_NOT_OPEN` (it is already
won or lost) and `DISPUTE_DEADLINE_PASSED`. `GET /v1/disputes/{id}` shows the dispute's status, why it last changed (`cause`),
the merchant's answer and when the network ruled (`decidedAt`).

In the sandbox the simulated card network opens a dispute when asked. The order must be paid by card on its `checkoutUrl`
(test card `4111 1111 1111 1111`; the sandbox's `/pay` pays by UPI) and confirmed:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/orders/<orderId>/dispute \
  -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
  -d '{"amount":"4000.00","reason":"NotReceived"}'
```

Both fields are optional: the amount is all the customer has not had back, and the reason `Fraud` (or `NotReceived`,
`NotAsDescribed`, `Duplicate`, `CreditNotProcessed`, `Other`). A payment is disputed once, so asking again returns the
same dispute. A dispute outside the rules is refused with `422` and its code: `DISPUTE_NOT_SUPPORTED` (not a card
payment the processor took and kept, an order not yet completed, or a payment the simulated network has forgotten, see
below), `DISPUTE_EXCEEDS_PAYMENT` (nothing, or more than the customer has not had back) or `INVALID_REQUEST` (an unknown
reason). `GET /v1/disputes` lists the merchant's disputes, newest first (`?limit=`, 50 unless asked, 1 to 200);
`GET /v1/disputes/{id}` shows one, and `GET /v1/orders/{id}/disputes` an order's.

The simulated card network also rules, for the merchant (`Won`) or against it (`Lost`), as a real one would tell the gateway:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/disputes/<disputeId>/decide \
  -H "Authorization: Bearer $key" -H "Content-Type: application/json" \
  -d '{"outcome":"Won"}'
```

The network rules for the merchant only on a dispute the merchant has answered (`DISPUTE_NOT_ANSWERED`), and does not rule
again on one that is already won or lost (`DISPUTE_ALREADY_DECIDED`); asking again for the way a dispute already ended just
returns it.

A disputed payment is not also refunded: the network has already taken the money back, so a refund is refused with
`PAYMENT_DISPUTED`. In the sandbox the simulated card network forgets payments when the API restarts, so a payment taken
before a restart cannot be disputed or ruled on: asking is refused with `DISPUTE_NOT_SUPPORTED` and a message that says so.
Disputes already recorded are kept when the gateway stores to PostgreSQL.

Reviewers see every merchant's disputes in the console (README, Reviewer console) and over the reviewer API:
`GET /v1/review/disputes` (those still going, nearest deadline first), `GET /v1/review/disputes/ended` (the last 50 won or
lost), `GET /v1/review/disputes/{id}` (one in full, with the merchant's answer and its history) and
`GET /v1/review/disputes/{id}/webhooks` (how each notification to the merchant went); and `GET /v1/review/refunds/pending`
lists the refunds the payment network has not yet confirmed, longest first. A reviewer only watches: the merchant answers and
the card network rules.

The gateway's payment worker (`Gateway:Processing`, every few seconds) closes the disputes left unanswered past their
deadline, up to `Gateway:Processor:SweepBatchSize` at a time, the oldest first. Its other sweeps (the payments, and the
merchants' refunds the network could not take at first) are separate: one that fails is logged and tried again on the next
pass, and never keeps a dispute from being closed on time. Email alerts warn when a dispute still waiting for the merchant has
`DisputeDeadlineWarnHours` (48) or less left, when one is still open after its deadline (the worker is not running), and when a
refund has waited `RefundPendingAfterMinutes` (60) for the network (README, Email alerts).

Working assumptions for your lawyer and accountant, not advice: the merchant has 7 days; it answers once, with text only;
the merchant owes the disputed amount from the moment the network takes it until the network rules for the merchant; a lost
dispute leaves it with the merchant; the sandbox charges no dispute fee; and a dispute of an order not yet completed is
refused. What is owed for disputes counts against the refund limit (`Gateway:Refunds:MaxOwedByMerchant`) from the moment the
network takes the money until the merchant wins; the limit is judged on what the books say the merchant owes, plus refunds
still waiting for the network.

### What a merchant owes the gateway

A merchant owes the gateway what the gateway paid out for it after the merchant had been paid: a refund (`Refund` in the
statement) and a card dispute the network took back (`Chargeback`, until the merchant wins it: `ChargebackReversed`).
`GET /v1/balance` shows the total as `owedToGateway`. The most a merchant may owe at a time is `MaxOwedByMerchant` (see
[Merchant refunds](#merchant-refunds)); the limit is judged on what the books say the merchant owes, plus refunds still waiting for
the network, so disputes count toward it.

**It is taken out of the merchant's next settlement.** When a card or UPI order, or a payment made in a stablecoin, falls due to be
paid out, the gateway first looks at what the merchant owes in the currency the customer paid. It decides once, under the lock on
the merchant's refunds and disputes (so a refund arriving at that moment is counted or left for the next payment, never both), and
saves the decision on the order or the payment before it sends anything:

- A settlement worth more than the debt repays all of it. The crypto kept back is what the debt is worth at the payment's market
  rate, rounded down, and the merchant is sent the rest.
- A settlement worth less repays what it is worth, rounded up, and is taken whole: nothing is sent, the order or payment is
  complete at once, and what is still owed waits for the next payment. The merchant is never charged more than it owes; the
  gateway carries the rounding.
- When nothing is owed the decision is saved all the same, as "nothing taken", so a send that is repeated after a failure sends
  the same amount and never asks the books again.

**A dispute can be won after its amount was taken out of a settlement.** The gateway then has that much of the merchant's money:
`owedToGateway` is below zero, and the merchant's page shows it as "We owe you". It goes towards what the merchant owes next, for a
refund or a dispute. Known limit: until then the gateway keeps it, because nothing pays it out, and reviewers do not see it.

The merchant sees it on the order or the payment, next to the settlement that was really sent:

```json
"setOff": { "owedCurrency": "INR", "owedRepaid": "2500.00", "taken": "29.500000", "amountSent": "84.911400" }
```

and in its statement as `SettlementSetOff` (the crypto kept back, which leaves what is waiting to settle without being sent) and
`OwedRepaid` (the debt it repays). `setOff` is `null` when nothing was taken. The ledger records it as `SETTLEMENT_SET_OFF`, through
a clearing account of the gateway's own (`assets:merchant_set_off_clearing`) in each of the two assets, so the books balance in both;
`CRYPTO_SENT` then pays out only the rest, and a settlement taken whole gets `SETTLEMENT_CLOSED`, which keeps the network fee the
quote charged. The crypto kept back stays in the custodian's wallet and is owed to nobody, and the custody partner's report still
matches the books, because the transfer is recorded for what was really sent. A payment paid out in rupees is not set off: it is
sold and paid through the exchange and the payout network, not sent in a stablecoin.

The database holds the rules whatever the code does: a set-off is written once, only while the order or payment waits to be
sent, in its own two assets and never taking more than the merchant would be sent; one is sent only after it is decided, for
exactly what is left; and one is completed with nothing sent only when all of it was taken and not before the merchant fell due
(migrations 029 for orders and 030 for payments; refusals `OR009` to `OR012`).

**A merchant that owes and has nothing to take it from is flagged to a reviewer.** A merchant that is paid as soon as it sells will
always owe something for a moment before its next settlement takes it, so the flag is for a debt that stays: one that has gone
`MerchantOwesAfterDays` (7) without being repaid while none of the merchant's payments is waiting to be paid out. A reviewer reads
every merchant that owes, the one that has owed longest first, with what it owes in each currency, since when, when its next
payment falls due, and whether anything waits at all:

```bash
curl -s http://127.0.0.1:5080/v1/review/merchants/owing -H "Authorization: Bearer $reviewer_session"
```

A debt begins when the merchant's balance goes above nothing and lasts until it is repaid to nothing: repaying part of it, or
owing more on top, does not start a new one. The same merchants are reported by email alert (README, Email alerts), which names the
merchant and the number of days and never an amount. A reviewer cannot record a repayment or write a debt off yet, so such a debt
stays on the books until a settlement takes it. The reviewer console lists these merchants too (README, Reviewer console), and marks the ones the alert reports.

Known limits: a payment paid out in rupees is not set off; a debt in a currency the payment was not made in is left for one that
is; the quoted network fee is kept when a settlement is taken whole, though nothing was sent; the list reads each owing merchant's
whole history to find since when it has owed, which is fine for the sandbox and wants a stored balance at volume. When the gateway
may take a merchant's money, and from which payments, is for your lawyer (compliance backlog A4 and A16); how a set-off, a lost
dispute and a debt that is never repaid are shown in the books and taxed is for your accountant (D8).

### Hosted checkout page

Every order's `checkoutUrl` is a link to a page the gateway hosts. The merchant sends its customer there (a redirect
or a link); the customer sees the merchant's name, the amount in rupees (₹1,25,000.00) and how long the price is held,
and pays by UPI, card, netbanking or bank transfer. The details go to the gateway's own
[payment processor](#payment-processor), which asks the payment network. If the bank wants a check, the page asks for
the one-time password, tells the customer to approve the request in their UPI app, or, for netbanking, to approve the
payment at their own bank; it then shows the result and updates by itself. The customer picks a bank from a list; the
gateway never sees a bank login. A payment that does not go through is explained in plain words with the forms back, so the customer
can try again, and a card number or address that is not accepted is never repeated back. Nothing typed is put into a
page, an address or a log.

Bank transfer asks for nothing. Choosing it shows the account made for this payment (beneficiary, account number, IFSC
and bank), the exact amount, the time it must arrive by and the networks that may be used, with buttons to copy them;
the page updates when the money arrives. While it waits, another way to pay can be chosen, but not a second transfer,
whose new account would turn away money already sent to the first. Money that pays nothing (a wrong amount, late money,
a second transfer) is said on the page, with whether it has been sent back and the bank's return reference. A transfer
that ran out of time says the money was not received in time, and will be sent back if it arrives late.

In the sandbox the page also lists the test instruments below and has a button that pays with the test UPI address. A
netbanking payment waits for the customer at a stand-in for the bank's own page: two buttons, Approve and Decline, and
nothing to type. A bank transfer has two buttons that stand in for the customer's bank app: one sends the exact amount
and one a wrong amount, which is then sent back.

**Sandbox test instruments.** Only these are accepted: any other card number, even a valid one, and any other UPI
address is refused, and nothing is kept. Use any expiry date in the future, any 3-digit security code (4 digits for
American Express) and the one-time password `123456`.

| Card | What happens |
|---|---|
| `4111 1111 1111 1111` (Visa) | Approved |
| `4242 4242 4242 4242` (Visa), `5555 5555 5555 4444` (Mastercard) | Asks for the one-time password, then approved |
| `3782 8224 6310 005` (American Express) | Approved (four-digit security code) |
| `4000 0000 0000 3220` (Visa) | Asks for the one-time password, which is never accepted |
| `4000 0000 0000 0002`, `4000 0000 0000 9995`, `4000 0000 0000 0069`, `4000 0000 0000 0127` | Declined: by the bank, insufficient funds, expired card, incorrect security code |
| `4000 0000 0000 0259` | The card network is unavailable |

| UPI address | What happens |
|---|---|
| `success@sandbox` | You approve the request, and it is paid |
| `insufficient@sandbox` | You approve the request, and the bank declines: insufficient funds |
| `timeout@sandbox` | The request is never answered and times out |
| `invalid@sandbox` | The address does not exist |
| `unavailable@sandbox` | The UPI network is unavailable |

| Bank (netbanking) | What happens |
|---|---|
| `sandbox-bank` ("Sandbox Bank") | You approve at the bank, and it is paid |
| `sandbox-bank-low` ("Sandbox Bank (low balance)") | You approve at the bank, and the bank declines: insufficient funds |
| `sandbox-bank-silent` ("Sandbox Bank (no answer)") | The bank never answers, and the payment times out |
| `sandbox-bank-offline` ("Sandbox Bank (offline)") | The bank cannot be reached |

Any other bank is refused (`TEST_BANK_ONLY`) without being repeated back, and nothing is kept.

With the earlier partner (`Gateway:Fiat:Provider=SandboxPartner`) the page has no forms, only a sandbox button that
simulates that partner's payment.

Customers see one of: waiting for payment, payment received, refund started, refunded, or expired. Review,
rejection and freezing all look like "payment received", so nothing tips off a customer under suspicion.

The link is signed (HMAC-SHA256 of the order ID), so it cannot be guessed or changed to another order, and it is the
customer's only credential: no account, no cookie. Settings:

```bash
export Gateway__Checkout__BaseUrl=https://pay.example.com   # the public address the pages are served from
export Gateway__Checkout__LinkSecret=<at least 32 random characters, for example from: openssl rand -hex 32>
export Gateway__ApiKeys__Clients__0__DisplayName="Acme Books"                       # what customers see
export Gateway__ApiKeys__Clients__0__CheckoutReturnUrl=https://acme.example/paid    # optional "Back to" link
```

Without a `LinkSecret`, links use a random secret that changes on every restart; set one for PostgreSQL storage or
more than one instance. The return link gets `?order=<id>` added; anyone can open that address, so the merchant
must confirm the payment through the API or a webhook, never from the redirect alone. Deadlines are shown in
`Gateway:Checkout:TimeZone` (India Standard Time by default).

**Paying in crypto.** A payment in crypto has its own page, at the `checkoutUrl` of the payment (`/pay/<link>`). It shows
the merchant's name, the price in rupees, the exact amount of the stablecoin to send, the network and the address (each with
a button that copies it, and the address in a block that can be selected whole), the time left and two plain warnings: send
only that coin on that network, in one transfer of exactly that amount. Once the transfer is seen it shows the confirmations
as they build ("3 of 12 so far") and updates by itself; then it says the payment was received. A transfer of the wrong amount, or
one that reaches the network after the time is up, is explained as such and shown as refunded, with what was sent back and
what was kept for the network. Review, rejection and freezing look like "payment received" here too, and a refund after a hold
gives no reason. In the sandbox the page has a form that sends from a made-up test wallet (the exact amount, the exact amount
not yet confirmed, or too little) and, while confirming, a button that adds the blocks. The page is built exactly like the one
for cards and UPI: one document, nothing loaded from another site, the same strict headers, and it works without script (the
script only counts down, refreshes and copies). Its link is signed for that purpose alone, so a link to a payment never
opens an order and a link to an order never opens a payment. The return link gets `?payment=<id>` added.

### Settlement wallets

Each merchant registers the wallet it is paid into, one per network (Tron, Polygon, Ethereum and Solana by
default), with its merchant key:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/settlement/wallets -H "Authorization: Bearer $key" -H "Content-Type: application/json" -d '{"network":"polygon","address":"0x...","label":"Treasury"}'
```

Every new wallet is screened. The merchant sees one of these statuses, never the screening detail:

| Status | Meaning |
|---|---|
| `CoolingOff` | Screened clean; it can receive payments from `usableFrom` (24 hours after registration by default). A merchant that did not register it should disable it at once. |
| `UnderReview` | Waiting for a reviewer: screening found risk or could not finish. A sanctioned wallet stays here until a reviewer rejects it; it can never be approved. |
| `Active` | Receives the merchant's payments on its network. |
| `Replaced` | A newer wallet for the network took over when it became usable. Until then this one stayed active. |
| `NotAccepted`, `Disabled` | Declined by a reviewer, or withdrawn by the merchant (`POST /v1/settlement/wallets/{id}/disable`) or a reviewer. |

Orders pay out only to the merchant's `Active` wallet for the quote's network; without one, an order is refused
with `NO_SETTLEMENT_WALLET`, and an order request that names its own `destinationAddress` is refused with
`DESTINATION_NOT_ACCEPTED`. Each order screens the wallet again, so one flagged after its approval stops receiving
payments. Only one change per network can be waiting at a time. Reviewers see waiting wallets with their screening at
`GET /v1/review/settlement-wallets` and decide with `/approve`, `/reject` or `/disable`, each with a `reason`.
Settings are under `Gateway:Settlement`: `CoolingOffHours` (24) and `Networks` (`tron,polygon,ethereum,solana`).
For local testing, `Gateway__Settlement__CoolingOffHours=0` makes clean wallets usable at once.

### Payout destinations

A merchant that is to be paid in rupees (crypto to fiat, milestone M9) registers the bank account or UPI address it is paid
into, with its merchant key. Two kinds, one in use at a time for each:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/payout-destinations -H "Authorization: Bearer $key" -H "Content-Type: application/json" -d '{"kind":"BankAccount","accountNumber":"100000000001","ifsc":"TEST0000001","label":"Main account"}'
curl -s -X POST http://127.0.0.1:5080/v1/payout-destinations -H "Authorization: Bearer $key" -H "Content-Type: application/json" -d '{"kind":"UpiAddress","upiAddress":"test.merchant@testbank"}'
```

The details go to the payout partner, which confirms the account exists and is open and says whose it is. The gateway keeps the
partner's reference and a masked form (`Test Bank XXXX0001`, `t***@testbank`), never the account number; the response and every
notification show only the masked form. The name the bank holds on the account is compared with the merchant's name (the
`DisplayName` of its API client, or its client ID): an account in the merchant's own name is accepted, any other waits for a
reviewer. The merchant sees one of these statuses, never the name on the account or anything about the check:

| Status | Meaning |
|---|---|
| `CoolingOff` | Checked and in the merchant's own name; it can be paid into from `usableFrom` (24 hours after registration by default). A merchant that did not register it should disable it at once. |
| `UnderReview` | Waiting for a reviewer: the name on the account is not the merchant's, or the holder looks risky. A holder on a sanctions list stays here until a reviewer rejects it; it can never be approved. |
| `Active` | Paid into, for its kind. |
| `Replaced` | A newer destination of the same kind took over when it became usable. Until then this one stayed active. |
| `NotAccepted`, `Disabled` | Declined by a reviewer, or withdrawn by the merchant (`POST /v1/payout-destinations/{id}/disable`) or a reviewer. |

Registering the same account again returns it (200). Only one change of each kind can be waiting at a time
(`PAYOUT_DESTINATION_CHANGE_PENDING`). Refusals: `INVALID_REQUEST` (no `kind`, or fields of the other kind), `INVALID_PAYOUT_DESTINATION`
(not the shape of an account number, an IFSC code or a UPI address), `PAYOUT_DESTINATION_NOT_VERIFIED` (no such open account),
`TEST_ACCOUNTS_ONLY` (the sandbox accepts only the published test accounts, in [docs/own-gateway.md](docs/own-gateway.md)). When the
partner cannot be reached nothing is registered and the answer is `503` with `Retry-After: 30` and the code
`PAYOUT_VERIFICATION_UNAVAILABLE`; try again later. Setting: `Gateway:Payouts:CoolingOffHours` (24, from 0 to 720).

Settings for paying a merchant in rupees (all optional; the default networks, limits and charges are **placeholders, not any
bank's rules**, and have to come from the payout partner before they mean anything):

| Setting | Default | Meaning |
|---|---|---|
| `Gateway:RupeeSettlement:SpreadBasisPoints` | `50` | The gateway's margin on selling the stablecoin, taken once from the price (50 is 0.5%). |
| `Gateway:RupeeSettlement:Rails` | `Upi:1-100000:0, Imps:1-500000:5, Rtgs:200000-100000000:25, Neft:1-100000000:2` | The payout networks in the order they are tried, each `Rail:minimum-maximum:charge` in rupees; the first whose limits hold what is left after its charge is used. |
| `Gateway:RupeeSettlement:PayoutRetryMinutes` | `15` | How long after a payout fails it is sent again (1 to 1440). |
| `Gateway:RupeeSettlement:MaximumPayoutAttempts` | `5` | How many times a payout is sent, counting the first, before a person decides (1 to 20). |

A mistyped setting stops the API at start-up. A payment is paid out in rupees, and its steps (sale, payout, retries) run, in the
sandbox and is stored in PostgreSQL; a merchant asks for it with `"settleIn":"INR"` (see the walkthrough above). The simulated exchange
and payout network, the test accounts that make a payout fail on purpose, and the rules for retries are described in
[docs/own-gateway.md](docs/own-gateway.md).

### Daily reconciliation

Each morning after 06:00 India time, the API compares every provider's settlement report for the previous
day (midnight to midnight, India time) with the books, matching movements by the provider's own ID, and
records the result. There are five providers: whoever collects rupees (the gateway's own processor, which lists the payments it took, the refunds it returned, the chargebacks the card network took back, on the day it opened each dispute, and the money a won dispute gave back, on the day the network ruled; or the earlier
simulated partner); the custody partner, whose report covers both ways of paying: the crypto it sent to merchants for
orders paid by card or UPI, and for payments made in crypto every transfer that reached a deposit address it handed out, the
payouts to merchants and the refunds; the exchange that sells a customer's stablecoin for a merchant paid in rupees (each sale,
by the exchange's reference, with what it paid in rupees); and the payout network (each payout that went through, by its UTR,
at the time the network says it went through; one still on its way, or one that failed or came back, moved no money for good
and is not listed); and the bank that receives bank transfers, whose statement of the money that arrived, went back or was
refunded is compared not with the books but with the gateway's record of each transfer (the processor's report ties that record
to the books). Money the bank has and the gateway never recorded, such as a credit its feed lost, shows as
`MISSING_IN_LEDGER`, and a transfer the gateway recorded that the statement does not show as `MISSING_IN_REPORT`. A transfer to a deposit address that no payment accepted (a second transfer, or another
coin) shows as `MISSING_IN_LEDGER`: crypto in custody that the books do not have; so does a payout the network made that the
gateway has not yet seen go through. (In the sandbox each partner's report is made from what the simulation did, so it forgets
everything when the gateway restarts.) It checks the day before again, so a movement a provider reports a day late, or one the
gateway records a day late, stops showing as a difference. A run never changes the books; each difference is for a person to investigate:

| Code | Meaning | Typical cause |
|---|---|---|
| `MISSING_IN_LEDGER` | The provider reports a movement the books do not have. | A payment whose webhook never arrived: the customer has paid, but the order has not moved. Or crypto sent to a payment's deposit address that the payment did not accept, or that is still waiting for confirmations. The most urgent. |
| `MISSING_IN_REPORT` | The books have a movement the provider does not report. | The provider placed it on another day, or a recording error. |
| `AMOUNT_MISMATCH` | Both have it, with different amounts or currencies. | A partial capture, a fee taken out of the amount, or a recording error. |
| `DUPLICATE_IN_LEDGER`, `DUPLICATE_IN_REPORT` | One movement appears twice on one side. | PostgreSQL refuses to book a movement twice, so a duplicate in the books means data was changed outside the gateway. |

To reconcile a finished day now, and to see past runs, first sign in as a reviewer. This reads the password without
showing it or keeping it in your shell history (needs `jq`):

```bash
read -r -p "Username: " u; read -r -s -p "Password: " p; echo; read -r -p "Code: " c
```

```bash
reviewer_token=$(jq -n --arg u "$u" --arg p "$p" --arg c "$c" '{username:$u,password:$p,code:$c}' | curl -s -X POST http://127.0.0.1:5080/v1/review/sign-in -H "Content-Type: application/json" -d @- | jq -r .token); unset p
```

```bash
curl -s -X POST http://127.0.0.1:5080/v1/review/reconciliation/runs -H "Authorization: Bearer $reviewer_token" -H "Content-Type: application/json" -d '{"day":"2026-11-24"}'
```

```bash
curl -s "http://127.0.0.1:5080/v1/review/reconciliation/runs?day=2026-11-24" -H "Authorization: Bearer $reviewer_token"
```

Settings are under `Gateway:Reconciliation`: `TimeZone` (default `Asia/Kolkata`), `RunAfterHour` (6),
`LookbackDays` (2), `CheckIntervalMinutes` (15) and `Enabled`. In the sandbox, the simulated payment provider
publishes its report from its own records, so a payment made with `/v1/sandbox/orders/{id}/pay` matches, and so
does the sandbox bank. Those records are kept in memory: after a restart with PostgreSQL storage, payments and
transfers from before the restart show as `MISSING_IN_REPORT`. A real provider's reports do not forget.

## Run it in containers, behind HTTPS

Docker with Compose runs PostgreSQL, the API and an HTTPS proxy (Caddy) together. The API's container is never
published directly: everything goes through the proxy, which also redirects plain HTTP to HTTPS.

1. Settings, in two files that are never committed:

   ```bash
   cp .env.example .env
   ```

   ```bash
   cp gateway.env.example gateway.env
   ```

   In `.env`, choose a database password. In `gateway.env`, put your merchant key's hash (step 1 of "Run it
   locally"), a checkout link secret (`openssl rand -hex 32`), a key for merchants' secrets (`openssl rand -base64 32`,
   see [Merchant accounts](#merchant-accounts)), and the four lines the reviewer setup command
   printed, without `export`. The API refuses to start while a placeholder is left in.

2. Build and start:

   ```bash
   docker compose --profile gateway up -d --build --wait
   ```

3. Open <https://localhost/review>. The certificate comes from Caddy's own local authority, so the browser warns
   about it the first time. To have this machine trust it, copy it out and add it to your system's trusted
   certificates (on macOS, open the file in Keychain Access and mark it trusted):

   ```bash
   docker compose --profile gateway cp proxy:/data/caddy/pki/authorities/local/root.crt caddy-local-root.crt
   ```

   The wallet's app for people is at <https://localhost/wallet/>, on test money ([docs/wallet.md](docs/wallet.md)).

4. Check the whole setup from outside, as CI does on every push:

   ```bash
   ./deploy/smoke-test.sh
   ```

   On a stack of its own, which it throws away afterwards, CI also takes on a new merchant from its sign-in link to its first payment
   (`deploy/onboarding-test.py`), and signs a made-up person up for a wallet, up to their first payment (`deploy/wallet-test.py`). Do not run
   these on a stack you want to keep: the gateway never deletes a merchant or a wallet.

`docker compose --profile gateway down` stops everything; the database and certificates stay in Docker volumes
(`down --volumes` deletes them). `docker compose up -d` without the profile still starts only PostgreSQL, for
running the API with `dotnet run`.

What runs:

| Container | Reachable from | Notes |
|---|---|---|
| `proxy` (Caddy 2.10) | `127.0.0.1:80` and `:443` on this machine (`GATEWAY_BIND`, `GATEWAY_HTTP_PORT`, `GATEWAY_HTTPS_PORT`) | Terminates TLS, adds HSTS, limits request bodies to 1 MB, answers `/review` and `/v1/review` only from `GATEWAY_REVIEW_FROM` (private networks by default) and keeps checkout links out of its access log. Merchants sign in from anywhere, at `/merchant`, and anybody can open the wallet's app, at `/wallet/`. |
| `api` | The proxy only | Non-root, read-only file system, no Linux capabilities. Trusts `X-Forwarded-For` only from the proxy's fixed address, so sign-in limits apply per real client. |
| `postgres` | The API, and `127.0.0.1:5433` for your own tools | Its network with the API has no way out to the internet. |

On a server, with your domain's DNS pointing at it and ports 80 and 443 open, set in `.env`:
`GATEWAY_DOMAIN=<your domain>`, `GATEWAY_TLS=<an email address for certificate notices>` (Caddy then gets a
public certificate from Let's Encrypt and renews it), `GATEWAY_BIND=0.0.0.0`, and `GATEWAY_REVIEW_FROM=<your
office or VPN ranges>`. Once the site must only ever be reached over HTTPS, set `GATEWAY_HSTS_SECONDS=31536000`.
On a real server, keep the values from `gateway.env` in the hosting platform's secret store, and back up the
database volume. The gateway is still sandbox-only there: it refuses to start in any other mode.

### Database backups

The `backup` container backs up the database every night at 02:30 India time, and once whenever it starts. Each
backup is restored into a scratch database and checked (the ledger balances, every journal entry is whole, the
append-only protections are in place, and no rows are missing from any table whose rows are never deleted) before it is
kept. It is then encrypted with
[age](https://age-encryption.org) to your public key, so a copy on this server, or anywhere else, can only be read
with the private key that you keep elsewhere.

1. On your own computer, make the key pair (install age with `brew install age`, `apt install age` or
   `winget install FiloSottile.age`):

   ```bash
   age-keygen -o backup-key.txt
   ```

   Keep `backup-key.txt` off the server: in your password manager, and printed in a safe place. Without it no
   backup can ever be read, by you or anyone else. A second key for a second trusted person can be added later.

2. Put the public key (the `age1...` line it printed) in `.env`, then start or restart the stack:

   ```bash
   BACKUP_AGE_RECIPIENTS=age1...
   ```

Backups land in `./backups` (`BACKUP_DIR`), with a checksum file each, and are deleted there after 14 days
(`BACKUP_KEEP_DAYS`). `docker compose --profile gateway ps backup` shows `unhealthy` if the last backup failed or
none has succeeded for 26 hours, and the container's log says why. To back up at once:

```bash
docker compose --profile gateway exec backup gateway-backup
```

**Restore drill (monthly is reasonable).** This restores a backup into a new database, checks it, and never
touches the live one:

```bash
docker compose --profile gateway run --rm -v "$PWD/backup-key.txt:/run/secrets/backup-key:ro" backup gateway-restore gateway-20261126T210000Z.dump.age
```

It prints the new database's name and how to remove it afterwards. In a real recovery, stop the API, point its
connection string at the restored database (or rename the databases), and start it again. Anything after the
backup's time is not in it; for real money, add the managed database's continuous point-in-time recovery as well.
Give the API the same `Gateway__Secrets__Key` as before. No backup holds it, and without it no merchant can sign in or be
notified until it has a new link and has set its webhook again, and nobody with a wallet can use their PIN until they
have chosen another one.

**Off-site copies.** A backup on the same disk as the database does not survive losing that disk. Set
`BACKUP_COPY_TO` to an [rclone](https://rclone.org) destination, such as S3-compatible storage in an India region,
and put its credentials in `backup.env` (never committed), for example:

```bash
RCLONE_CONFIG_OFFSITE_TYPE=s3
RCLONE_CONFIG_OFFSITE_PROVIDER=AWS
RCLONE_CONFIG_OFFSITE_REGION=ap-south-1
RCLONE_CONFIG_OFFSITE_ACCESS_KEY_ID=<from your storage provider>
RCLONE_CONFIG_OFFSITE_SECRET_ACCESS_KEY=<from your storage provider>
```

with `BACKUP_COPY_TO=offsite:<bucket>/gateway` in `.env`. Copies are only ever added there; set how long the
storage keeps them with its own retention rules.

## API

| Method and path | Purpose |
|---|---|
| `GET /health`, `GET /v1/environment` | Liveness; confirms `Sandbox` and `realFundsMovement: false`. No key needed. |
| `GET /v1/assets` | Supported currencies and crypto assets. |
| `POST /v1/quotes` | Price a fiat amount into a crypto asset. The answer shows the service fee and the GST on it as separate figures, then the amount converted (`serviceFee`, `gst`, `netSourceAmount`). |
| `GET /v1/pricing` | The fee terms the merchant's next quote will use: the service fee (`serviceFeeBasisPoints` and `serviceFeePercent`), a fixed fee and a minimum fee in rupees, the GST on the fee, the spread, the pricing `version`, and whether the terms are the merchant's own (`customTerms`). |
| `GET /v1/settlement/schedule` | The schedule the merchant is paid on: `mode` (`Immediate` or `Daily`), `cutOffUtc` and `delayDays` (`null` for `Immediate`), and whether any of it is the merchant's own (`customTerms`). |
| `GET /v1/balance` | What the gateway is holding for the merchant and has not sent yet (`waitingToSettle`) and what the merchant owes the gateway for refunds and disputes (`owedToGateway`): one amount for every asset that is not zero, worked out from the ledger, with `asOf`, and `nextSettlementAt`, when the merchant is next due to be paid (`null` when no payment is waiting for its day). |
| `GET /v1/statement?from=yyyy-MM-dd&to=yyyy-MM-dd&skip=0&limit=100` | The merchant's books over a period of days in India time (the last 30 by default, 366 at most): the balances at the start and the end (`opening`, `closing`), the `totals` by type and asset, and a page of the movements (fee, GST, settlement due and sent, network fee, refund, chargeback and its reversal), oldest first, with `hasMore`. Opening plus the movements is the closing. |
| `POST /v1/orders` | Accept a quote (`quoteId`, `customerId`). Pays out to the merchant's active settlement wallet for the quote's network. Requires an `Idempotency-Key` header. |
| `GET /v1/orders/{id}`, `GET /v1/orders/{id}/ledger` | Order status and history, and `settlementDueAt`, when the merchant falls due to be paid (set once the crypto is bought); its journal entries. |
| `POST /v1/orders/{id}/refunds` | Refund all or part of a card or UPI payment the merchant has been paid for (`amount`, `currency`, `reason`). Requires an `Idempotency-Key` header. `201` with the refund: `Succeeded` once the network has returned the money, `Pending` while it waits. |
| `GET /v1/orders/{id}/refunds` | The order's refunds, oldest first. |
| `GET /v1/disputes`, `GET /v1/disputes/{id}` | The merchant's card disputes, newest first (`?limit=`, 50 unless asked, 1 to 200); one dispute, with its amount, reason, the network's case (`networkCaseId`) and its deadline for the merchant's answer (`respondBy`). |
| `GET /v1/orders/{id}/disputes` | The order's card disputes. |
| `POST /v1/disputes/{id}/evidence`, `POST /v1/disputes/{id}/accept` | The merchant answers a dispute still waiting for it, once, in its own words (`text`, at most 5,000 characters), or accepts it (it is lost at once). Both before the network's deadline; an answer is final. |
| `GET /v1/crypto-payments/assets` | The stablecoins a customer may pay in. |
| `POST /v1/crypto-payments` | Create a payment in crypto (`priceCurrency`, `priceAmount`, `payAsset`, `customerId`, and `settleIn: "INR"` to pay the merchant in rupees). The answer has the deposit address, the exact amount to send, the deadline and how the amount splits (fee, GST, network fee or, in rupees, spread and payout charge, and what the merchant receives). Requires an `Idempotency-Key` header. |
| `GET /v1/crypto-payments/{id}`, `GET /v1/crypto-payments/{id}/ledger` | The payment's status, deposit, settlement (or, paid in rupees, `payoutDestinationId` and the `payout` with its bank reference), refund and history, and its `checkoutUrl`; `settlementDueAt`, when the merchant falls due to be paid (set once the payment is approved, and not for a payment paid out in rupees); its journal entries. |
| `POST /v1/sandbox/crypto-payments/{id}/deposit`, `/confirm` | Simulate the customer's transfer (optional `amount`, `from`, `confirmed`) and the blocks that confirm it (optional `blocks`). |
| `POST /v1/webhooks/sandbox-fiat` | Payment-provider webhook (signature-verified, no API key). |
| `POST /v1/sandbox/orders/{id}/pay`, `/confirm` | Simulate the customer's payment and on-chain confirmations. |
| `POST /v1/sandbox/orders/{id}/bank-transfer` | Have the simulated bank send a transfer for the order (optional `amount`, `network`); the answer says whether it paid, was sent back or is still on its way. |
| `POST /v1/sandbox/orders/{id}/dispute` | Have the simulated card network dispute the order's card payment (optional `amount`, `reason`). |
| `POST /v1/sandbox/disputes/{id}/decide` | Have the simulated card network rule on a dispute (`outcome`: `Won` for the merchant, only once it has answered, or `Lost`). |
| `GET /v1/review/queue`, `GET /v1/review/orders/{id}` | Reviewers only: held payments, longest-waiting first, with an overdue flag; full screening reasons and the review log. |
| `POST /v1/review/orders/{id}/approve`, `/reject`, `/freeze`, `/release` | Reviewer decisions. Each needs a `reason`; `/freeze` also needs the `reportReference` of the report filed. |
| `POST /v1/review/orders/{id}/refund` | Reviewers only, with a `reason`: refund at once a card or UPI payment held by the risk rules alone (every reason `RISK_`), without a report. Refused (`REFUND_NOT_ALLOWED`) for one the compliance screening held, which is rejected, then frozen and reported; the database refuses it too. |
| `GET /v1/review/orders/{id}/webhooks` | Reviewers only: each merchant notification for the order, with its delivery state, attempts and last error. |
| `GET /v1/settlement/wallets`, `POST /v1/settlement/wallets` | The merchant's settlement wallets, newest first; register one (`network`, `address`, optional `label`). |
| `POST /v1/settlement/wallets/{id}/disable` | Withdraw one of the merchant's wallets. |
| `GET /v1/payout-destinations`, `POST /v1/payout-destinations` | The merchant's payout destinations, newest first; register one (`kind` `BankAccount` with `accountNumber` and `ifsc`, or `UpiAddress` with `upiAddress`; optional `label`). 201 when new, 200 when already registered; 503 with `Retry-After` when the payout partner cannot be reached. |
| `POST /v1/payout-destinations/{id}/disable` | Withdraw one of the merchant's destinations. |
| `GET /merchant` | The merchant's own page (no data in the page itself; merchants sign in on it). |
| `POST /v1/account/sign-in` | A merchant signs in (`clientId`, `password`, `code`) and gets a session `token` for `Authorization: Bearer`, with when it expires, the sign-in before this one and the attempts that failed since. Any mistake gives the same `SIGN_IN_FAILED` (401); too many attempts from one address give `TOO_MANY_ATTEMPTS` (429), and too many at once `SIGN_IN_BUSY` (503). |
| `POST /v1/account/invitation`, `POST /v1/account/invitation/accept` | Set up a sign-in with the link staff made. What comes after its `#` (`invitation`) is the credential, so there is no key or session. The first gives the merchant's ID and name, and a new authenticator key with its link and QR code; the second sets the `password` and that `authenticatorKey`, with a `code` from the app, and signs in. `INVITATION_NOT_VALID` for a link that was used, replaced, taken back or has expired. |
| `GET /v1/account` | Signed-in merchants only, as for the rest of `/v1/account`: the account, with its `status`, limits (`tier`), `pricing`, `settlementSchedule`, `webhook`, `returnUrl` and `business` (null until it sent one). |
| `POST /v1/account/business` | Send the business to be verified (`registrationNumber`). `201` with the masked number and its `status`: `Verified`, or `UnderReview` when a reviewer has to decide; later it may be `NotAccepted`. Refused with `INVALID_BUSINESS_NUMBER`, `TEST_BUSINESSES_ONLY`, `BUSINESS_NOT_FOUND`, `BUSINESS_UNDER_REVIEW`, `BUSINESS_ALREADY_VERIFIED` or `TOO_MANY_BUSINESS_CHECKS`; `BUSINESS_CHECK_UNAVAILABLE` (503) means try again later. |
| `GET /v1/account/keys`, `POST /v1/account/keys`, `POST /v1/account/keys/{keyId}/revoke` | The merchant's API keys by their last four characters, revoked ones too; make one (optional `label`), which answers `201` with the `apiKey`, shown this once (`TOO_MANY_API_KEYS` for a sixth in use); revoke one. |
| `PUT /v1/account/webhook`, `DELETE /v1/account/webhook`, `POST /v1/account/webhook/secret` | Say where the merchant's notifications go (`url`), or stop them; replace the secret they are signed with. The answer has the `secret` only when it was made just now. |
| `PUT /v1/account/return-url`, `DELETE /v1/account/return-url` | Set or remove the address the payment page sends customers back to (`url`). |
| `GET /v1/account/balance`, `GET /v1/account/statement` | The same as `GET /v1/balance` and `GET /v1/statement`, for a signed-in person. |
| `GET /v1/account/payments?find=&before=&limit=25` | The merchant's orders and payments in crypto in one list, newest first (100 at most): `paymentId`, `kind` (`Order` or `CryptoPayment`), `status`, `customerId`, the `price`, what the customer pays and the merchant gets, what was `refunded`, and where a `dispute` stands. `find` is a whole payment ID or customer ID. While `hasMore` is true, `before` with the last ID shown gives the next part. |
| `GET /v1/account/payments/{id}` | One payment in full: the `order` with its `quote`, or the `cryptoPayment`, as the merchant's server reads it; for an order also how the customer paid (`paidWith`), its `refunds` and `disputes`, and what can be refunded now (`refundable`: how much is `left`, the `most` one refund may be, `until` when, or the `refusal`). |
| `GET /v1/account/refunds?before=&limit=25` | The merchant's refunds of all its payments, newest first, in parts like the payments. |
| `POST /v1/account/payments/{id}/refunds`, `GET /v1/account/disputes`, `POST /v1/account/disputes/{id}/evidence`, `/accept`, `GET` and `POST /v1/account/settlement/wallets`, `/payout-destinations`, and `/{id}/disable` on both | The same as with an API key under `/v1/orders`, `/v1/disputes`, `/v1/settlement/wallets` and `/v1/payout-destinations`, by the same rules. A refund needs an `Idempotency-Key` header here too. |
| `POST /v1/account/sign-out` | Ends the merchant's session. |
| `GET /wallet/` | The wallet's app for browsers, if the gateway has it (the container image does). The files of the app only: what is in a wallet comes from the calls below. |
| `POST /v1/wallet/sign-up`, `POST /v1/wallet/sign-in` | Sign up for a wallet, or sign in to it (`email`, `password`). No key needed, as for the next two. A code is mailed: the answer has the `ticket` to send back with it, and until when it works. The sandbox mails nothing and shows the mail as `testMail`. |
| `POST /v1/wallet/session` | Finish signing up or in (`ticket`, `code`). `201` with the `token` that opens the wallet (`Authorization: Bearer`), shown this once, when it expires, and the `wallet`. |
| `POST /v1/wallet/emergency-freeze` | Freeze a wallet without signing in to it (`email`, `password`), when the phone is gone. |
| `GET /v1/wallet`, `GET /v1/wallet/movements?before=&limit=20` | With a wallet's token only, as for all that follow: the wallet with its `balances`, the most it may hold, the `person` it belongs to with where their papers stand, and `cardMoney`: what is between it and a card (`topUps` that have not ended, or that came to nothing in the last 24 hours, and `sendBacks` that have not arrived); its movements, the latest first (100 at most), with `next` to give as `before` for the ones earlier. |
| `PUT /v1/wallet/pin` | Choose the PIN, the first one or another (`password`, `pin`). The answer is the `person`, whose `pin` is `Chosen`; it is `Blocked` after five wrong ones. |
| `POST /v1/wallet/phones`, `DELETE /v1/wallet/phones/{id}` | Remember the phone that asks, and forget it again. `201` with the `phoneId` and the `secret` the phone has to keep, shown this once. |
| `POST /v1/wallet/phones/session` | On a phone that is remembered: open the wallet with the PIN alone (`secret`, `pin`). No key and no token needed. The answer is the one of `POST /v1/wallet/session`, or `401` when the phone is not remembered any more. |
| `POST /v1/wallet/papers` | Send the numbers of a passport and a visa (`passportNumber`, `visaNumber`) for staff to look at. The answers show the last four characters only. |
| `POST /v1/wallet/freeze`, `POST /v1/wallet/unfreeze` | Stop all money in the wallet and sign everybody out; lift that again after signing in. |
| `GET /v1/wallet/top-ups/terms` | What adding money by card costs and takes: the `currencies`, the least at once, the most now and in a month, the fee and the tax on it in percent, and in the sandbox the test cards (`test`). |
| `POST /v1/wallet/top-ups` | Ask what it costs to add an `amount` with a card in a `currency`. `201` with the `rate`, the `fee`, the `tax`, the `total` and what the card would be `charged`, and until when that holds (`heldUntil`). It agrees to nothing. |
| `POST /v1/wallet/top-ups/{id}/card`, `POST /v1/wallet/top-ups/{id}/code` | Agree to it with a test card (`number`, `expiryMonth`, `expiryYear`, `securityCode`), and give the `code` its bank asks for. Sent again, nothing happens twice. The answer is the top-up as it stands. |
| `GET /v1/wallet/top-ups/{id}` | How far it has got: `Offered`, `UnderWay`, `AwaitingCode`, `Added`, or `NotTaken`, `Returning` or `Returned` with the `reason`. |
| `POST /v1/wallet/send-backs` | Ask what would go back to the cards that paid, also after the visa. `201` with the `total` that leaves the wallet, the `parts` (each `card` with the `amount`, the `rate` and what it gets, `returned`), what no card can take (`stays`), and until when that holds (`heldUntil`). It agrees to nothing. |
| `POST /v1/wallet/send-backs/{id}/confirm`, `GET /v1/wallet/send-backs/{id}` | Agree to all of it, or ask how far it has got: `Offered`, `Returning`, `Returned`. Sent again, nothing happens twice. |
| `POST /v1/sandbox/wallet/payments` | Sandbox only: pay a test shop (`shop`, `amount`), once the papers are approved. Requires an `Idempotency-Key` header. `201` with the movement; asked again with the same key, the same movement. |
| `DELETE /v1/wallet/session` | Sign out: the token stops working. |
| `GET /v1/review/wallets/people`, `GET /v1/review/wallets/people/{walletId}`, `POST /v1/review/wallets/people/find` | Reviewers only: the people whose papers wait, longest first, and the last 50 who signed up; one in full, with their papers, what was found, the wallet's balance, the last 50 things they did with cards (`cardMoney`) and the history; and the one who signs in with an address (`email`). |
| `GET /v1/review/wallets/card-money` | Reviewers only: the money between people's cards and wallets that has not arrived yet, whatever has waited longest first (200 at most): each with its `kind` (`TopUp` or `SendBack`), its `status`, the `card`, how long it has waited (`waitingMinutes`) and whether that is long enough to be reported (`overdue`). |
| `POST /v1/review/wallets/people/{walletId}/papers/{checkId}/approve`, `/reject`, `/revoke` | Reviewer decisions about the papers a person sent, each with a `reason`. A passport that was reported lost, a person on a sanctions list and a visa that has ended cannot be approved. |
| `POST /v1/review/wallets/people/{walletId}/freeze`, `/unfreeze` | Reviewers only, with a `reason`: freeze somebody's wallet, or lift what staff froze. |
| `GET /v1/review/settlement-wallets`, `GET /v1/review/settlement-wallets/{id}` | Reviewers only: wallets waiting for review, with their screening and history. |
| `GET /v1/review/settlement-wallets/{id}/webhooks` | Reviewers only: the merchant notifications about a wallet, with their delivery state. |
| `POST /v1/review/settlement-wallets/{id}/approve`, `/reject`, `/disable` | Reviewer decisions on a wallet, each with a `reason`. A sanctioned wallet cannot be approved. |
| `GET /v1/review/payout-destinations`, `GET /v1/review/payout-destinations/{id}` | Reviewers only: payout destinations waiting for review (oldest first), or one in any state, with the merchant's name beside the name the bank holds, how they compare, the partner's screening and the history. Never an account number. |
| `GET /v1/review/payout-destinations/{id}/webhooks` | Reviewers only: the merchant notifications about a payout destination, with their delivery state. |
| `POST /v1/review/payout-destinations/{id}/approve`, `/reject`, `/disable` | Reviewer decisions on a payout destination, each with a `reason`. A destination whose holder is sanctioned cannot be approved. |
| `GET /v1/review/disputes`, `GET /v1/review/disputes/ended`, `GET /v1/review/disputes/{id}` | Reviewers only: every merchant's card disputes still going (nearest deadline first, with the merchant, the hours left and the merchant's answer), the last 50 that ended (the one that ended last first), and one in full with its history. They only watch: nothing changes a dispute. |
| `GET /v1/review/disputes/{id}/webhooks` | Reviewers only: the merchant notifications about a dispute, with their delivery state. |
| `GET /v1/review/merchants`, `GET /v1/review/merchants/{clientId}` | Reviewers only: every merchant, the ones staff opened (newest first) and then the ones in the settings, with where it is kept (`keptIn`: `Gateway` or `Settings`), its `status`, its `tier` and where its `business` stands (null when it sent none); one merchant, with its own terms (`ownFees`, `ownSchedule`; null where the gateway's rule applies), the `pricing` and `settlementSchedule` its next payment uses, since when it signs in, its open link, the site its notifications go to, its return address, its `business` with what was found about it (`registeredName`, `nameMatch`, `findings`, `canBeApproved`, the `provider` and its `reference`), its API keys by their last four characters, and its history. |
| `POST /v1/review/merchants` | Reviewers only: open a merchant account (`clientId`, `name`, `reason`, optional `fees` and `schedule`). `201`; it starts as `Onboarding` and takes no payments until it is activated. |
| `POST /v1/review/merchants/{clientId}/business/{checkId}/approve`, `/reject`, `/revoke` | Reviewer decisions about the business a merchant sent, each with a `reason`: accept or refuse one that waits, or take an approval back. |
| `POST /v1/review/merchants/{clientId}/activate`, `/suspend`, `/resume` | Reviewer decisions on whether a merchant may take payments, each with a `reason`. `BUSINESS_NOT_VERIFIED` for activating or resuming one without a verified business. |
| `POST /v1/review/merchants/{clientId}/name`, `/tier`, `/terms` | Reviewers only, each with a `reason`: the name customers see (`name`), the limits (`tier`: `Standard`, or `Verified` with a verified business), and the merchant's own terms (both `fees` and `schedule`, which replace the ones it has). |
| `POST /v1/review/merchants/{clientId}/invitation` | Reviewers only, with a `reason`: make the `link` the merchant sets up its sign-in with, shown this once. It works once, for 7 days, and a newer one stops an older one. `SECRETS_KEY_NOT_SET` when `Gateway:Secrets:Key` is missing. |
| `POST /v1/review/merchants/{clientId}/sign-in/remove`, `/webhook/remove`, `/return-url/remove` | Reviewers only, each with a `reason`: take away a merchant's sign-in (its sessions end, and an open link stops working), its webhook (it is notified of nothing more) or its return address. |
| `POST /v1/review/merchants/{clientId}/keys/{keyId}/revoke` | Reviewers only, with a `reason`: stop one of the merchant's API keys at once. |
| `GET /v1/review/merchants/owing` | Reviewers only: the merchants that owe the gateway money, the one that has owed longest first: what each owes in each currency and since when, when its next payment falls due (`nextSettlementAt`, null when none waits) and `nothingWaiting`, which says that nothing can take the debt out of a settlement. Reviewers cannot record a repayment or write a debt off yet. |
| `GET /v1/review/refunds/pending` | Reviewers only: the refunds merchants asked for that the payment network has not confirmed, longest first, with how long each has waited. |
| `GET /v1/review/bank-credits`, `GET /v1/review/bank-credits/returned` | Reviewers only: the money that arrived by bank transfer and is not finished with (at most 200, what arrived first first), and what was sent back (at most 50, latest first). |
| `GET /v1/review/ledger/balances` | Reviewers only: whole-ledger balances across all merchants, whether the ledger balances (`balancedPerAsset`), whether every entry that touches a merchant's accounts belongs to a merchant (`merchantsAddUp`, with the `unattributedEntries` that do not), and whether people's `wallets` hold what the ledger says they are owed: their `count`, what they hold (`held`), `addUp`, and the `differences`. |
| `GET /v1/review/system` | Reviewers only: the state of the database backups (`Ok`, `Failed`, `Stale`, `WaitingForFirst` or `NotSetUp`, with the latest successful attempt and the last seven), the problems the alert check sees now, and the alert emails sent lately. |
| `GET /v1/review/frozen` | Reviewers only: frozen payments, oldest first, with the reference of the report filed. |
| `GET /v1/review/crypto-payments/queue`, `GET /v1/review/crypto-payments/frozen`, `GET /v1/review/crypto-payments/{id}` | Reviewers only: payments in crypto held for a person (longest-waiting first, with an overdue flag, the paying wallet and the screening reasons), frozen ones, and one payment in full: its real status and every step, every screening decision and every review action. |
| `POST /v1/review/crypto-payments/{id}/approve`, `/reject`, `/freeze`, `/release` | Reviewer decisions on a payment in crypto, as for orders: each needs a `reason`, and `/freeze` also needs the `reportReference`. An approval pays the merchant, and a release sends the crypto back to the paying wallet (less the network fee), in the same call. The merchant sees only a hold, then a payout or a refund. |
| `GET /v1/review/crypto-payments/payouts` | Reviewers only: payouts of rupees that the gateway will not send by itself, longest-waiting first. `problem` is `DESTINATION_WITHDRAWN` (the payment's bank account or UPI address was withdrawn) or `RETRIES_STOPPED` (the bank sent the payout back, a limit, or no attempts left); each item gives the last reason, the payment's destination and its status, the merchant's destination of that kind in use now, and whether the payout can be sent again (`canRetry`) or elsewhere (`canRedirect`). |
| `POST /v1/review/crypto-payments/{id}/retry-payout`, `/redirect-payout` | Reviewer decisions on such a payout, each with a `reason`: send it again to the same destination, or to the merchant's destination of the same kind in use now (never one still in its cooling-off period). The payout is sent first, and the decision is recorded with it only once the network has confirmed that it took it. When the network does not answer, nothing is recorded and the answer is `503` with `Retry-After` (`PAYOUT_NETWORK_UNAVAILABLE`); it may still have taken the payout, and the next request finds that one instead of sending it twice. A payout it had already taken for another account is recorded for that account, and the decision is refused, because it was not carried out (`422`, `PAYOUT_ALREADY_SENT`). A payment's full view (`GET /v1/review/crypto-payments/{id}`) also shows the sale and every payout sent, with the partners and what the payout network charged. |
| `GET /v1/review/webhooks/failed?days=7` | Reviewers only: merchant notifications given up on in the last 1 to 90 days (7 by default), newest first. Merchants without a webhook URL are not listed. |
| `POST /v1/review/webhooks/{eventId}/retry` | Reviewers only: send a given-up notification again (`DELIVERY_NOT_FAILED` if it was delivered or is still being retried). |
| `GET /review` | The reviewer console (no data in the page itself; reviewers sign in on it). |
| `POST /v1/review/sign-in` | A reviewer signs in (`username`, `password`, `code`) and gets a session `token` for `Authorization: Bearer`, with when it expires. Any mistake gives the same `SIGN_IN_FAILED`; too many attempts from one address give `TOO_MANY_ATTEMPTS` (429). |
| `POST /v1/review/sign-out` | Ends the reviewer's session. |
| `GET /checkout/{link}`, `GET /checkout/{link}/status` | The customer's payment page and its status (no key: the signed link is the credential). |
| `POST /checkout/{link}/pay` | Sandbox only: the customer's simulated payment, then back to the page. |
| `GET /pay/{link}`, `GET /pay/{link}/status` | The customer's page for a payment in crypto and its status (no key: the signed link is the credential). |
| `POST /pay/{link}/sandbox-pay`, `/sandbox-confirm` | Sandbox only: a test wallet sends the transfer (`scenario`: `exact`, `unconfirmed` or `short`), and blocks confirm it; then back to the page. |
| `GET /v1/review/reconciliation/runs?day=yyyy-MM-dd&limit=30` | Reviewers only: reconciliation runs, newest first, with every difference found. Both parameters are optional. |
| `POST /v1/review/reconciliation/runs` | Reviewers only: reconcile a finished day now (`{"day":"yyyy-MM-dd"}`). |

Errors are `{"error":{"code":"...","message":"..."}}` with stable codes such as `QUOTE_EXPIRED`,
`KYC_REQUIRED` or `BELOW_MINIMUM_AMOUNT`. Amounts are strings so JSON clients never lose precision. Times are given to the
whole microsecond, the precision the database keeps, so a time in an answer, in a webhook or in an answer replayed for a
repeated `Idempotency-Key` is the same time when it is read again later.

## Tests

```bash
dotnet test FiatCryptoGateway.sln
```

The PostgreSQL tests start their own database in Docker, so Docker must be running. The browser tests open the gateway's pages in
Google Chrome, so it must be installed. To use another Chrome, Chromium or Edge, set `GATEWAY_TEST_BROWSER` to its path. One of the pages is the
wallet's app, which has to be built for browsers first ([app/README.md](app/README.md#run-it-in-a-browser)). To run all the others without a browser:

```bash
dotnet test FiatCryptoGateway.sln --filter "FullyQualifiedName!~Browser.Tests"
```

The wallet's app has its own tests, which need Flutter and no gateway ([app/README.md](app/README.md)):

```bash
cd app && flutter test
```

Database scripts (need `psql` and a PostgreSQL server, for example `docker compose up -d` after copying
`.env.example` to `.env`):

```bash
PGHOST=127.0.0.1 PGPORT=5433 PGUSER=gateway_app PGDATABASE=gateway PGPASSWORD=your-local-password ./db/migrate.sh
```

```bash
for test in db/tests/*.sql; do PGHOST=127.0.0.1 PGPORT=5433 PGUSER=gateway_app PGDATABASE=gateway PGPASSWORD=your-local-password psql --set ON_ERROR_STOP=1 --file "$test"; done
```

## Layout

| Path | Contents |
|---|---|
| `src/FiatCryptoGateway.Domain` | Money, assets, quotes, the order state machine, ledger and compliance rules. No I/O. |
| `src/FiatCryptoGateway.Application` | Order orchestration, provider interfaces, configuration, the sandbox-only safety gate. |
| `src/FiatCryptoGateway.Sandbox` | Simulated providers and in-memory stores. Real adapters will sit beside it. |
| `src/FiatCryptoGateway.Persistence.Postgres` | PostgreSQL stores, cross-instance order locks, and the migration runner. |
| `src/FiatCryptoGateway.Api` | HTTP API, sign-in by API key and by reviewers', merchants' and wallets' sessions, the checkout page, the reviewer console, the merchant's page, background workers. |
| `src/FiatCryptoGateway.ReviewerSetup` | The command that creates a reviewer account's settings and authenticator QR code. |
| `Dockerfile`, `docker-compose.yml`, `deploy/` | The container image, the database + API + HTTPS proxy + backup stack, the proxy's configuration (`deploy/Caddyfile`), the backup image and scripts (`deploy/backup`), and the container, onboarding, wallet and backup tests. |
| `app/` | The wallet's app for people, made with Flutter ([app/README.md](app/README.md)). |
| `db/` | PostgreSQL migration, runner and constraint tests. |
| `tests/` | The .NET tests: the rules and services (`FiatCryptoGateway.Tests`), the PostgreSQL stores (`FiatCryptoGateway.Persistence.Tests`), the API (`FiatCryptoGateway.Api.Tests`) and the pages in a real browser (`FiatCryptoGateway.Browser.Tests`). |
| `docs/` | [Architecture](docs/ARCHITECTURE.md), [decisions](docs/decisions.md), the plan for [our own payment gateway](docs/own-gateway.md), [people's wallets](docs/wallet.md), the [compliance backlog](docs/compliance-backlog.md) (what stands between the sample and real money, with an owner for each item) and the older [partner integration design](docs/partner-integration.md). |
