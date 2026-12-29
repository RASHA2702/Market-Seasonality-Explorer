# People's wallets

A person keeps money in an app in one country and spends it in another: that is the goal. This document says what is built, how it
works, and what stands between it and real money. The payment gateway for merchants ([own-gateway.md](own-gateway.md)) is the engine
under it: the same books, the same rules for money, and later the same shops to pay.

**WORKING ASSUMPTIONS, pending written advice from an Indian fintech lawyer and a chartered accountant. Not legal or tax advice.
Sandbox only:** the wallets hold made-up money of made-up people, and nothing here can take or pay real money.

## Decided so far

- **India first, for visitors.** The first customers are people who visit India: they add money from home, have it in rupees, and pay shops
  in India with it. Other countries follow one at a time.
- **A licensed company holds the money.** Only a licensed company may issue such a wallet in India. The gateway keeps the balances
  and the books, and never holds the money. In the sandbox the gateway plays that company (`sandbox-wallet-issuer`).
- **Rules that a law or the issuer sets are settings,** not code: the currency, the most a wallet may hold, and later the monthly limits.
- **One app** for Android, iPhone, Linux, the web, Windows and Mac, made with Flutter. A phone does everything. The other machines are for signing up,
  adding money and seeing the balance.
- **Not in it:** crypto, sending money to people, taking out cash, credit, and paying abroad for people who live in India.

## What works today (step 1)

| Part | What it does |
|---|---|
| The app | Its first screen, on Linux and in a browser, which gets it from the gateway: what is in the wallet, the latest movements, adding test money and paying a test shop. Every screen says that nothing here is real. |
| A test wallet | One press or one request opens one. The gateway makes up the holder's name, so that nobody enters a real one before the rules for keeping it are settled. |
| The balance | In rupees. It starts empty, changes only by a movement, and never goes below nothing. At most ₹2,00,000 fits in a wallet (a setting). |
| Movements | Money added and shops paid, numbered 1, 2, 3 without a gap. They are never changed or deleted. |
| Test money and a test shop | Money is added and spent by asking for it. Cards, exchange rates, shop codes and a PIN come in later steps. |
| The books | Each movement is in the gateway's ledger with exactly its amount: what the issuer holds for people, and what is owed to them. |
| The staff's check | The reviewer console and `GET /v1/review/ledger/balances` compare every wallet with the books. |

## Try it

**In a browser:** start the gateway [in containers](../README.md#run-it-in-containers-behind-https), whose image has the app in it, and open
<https://localhost/wallet/>. [app/README.md](../app/README.md) says how to get the app in a browser without containers, and on Linux as a program of its own.

**Without the app,** by asking for what its buttons ask for: start the gateway as in [Run it locally](../README.md#run-it-locally) and open
a test wallet. The answer has the `token` that opens it from now on, for 30 days; it is shown this once:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/wallets
```

```bash
token=<the token from the answer>
```

Add test money, and pay a test shop. Each needs an `Idempotency-Key`, a text of your own that stands for this one request: asked again
with the same key, nothing happens twice, and the answer is the movement that was made the first time.

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/wallet/money \
  -H "Authorization: Bearer $token" -H "Idempotency-Key: $(uuidgen)" -H "Content-Type: application/json" \
  -d '{"amount": 5000}'
```

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/wallet/payments \
  -H "Authorization: Bearer $token" -H "Idempotency-Key: $(uuidgen)" -H "Content-Type: application/json" \
  -d '{"shop": "Test Tea Stall", "amount": 480.50}'
```

Read the wallet and its statement, the latest movement first:

```bash
curl -s http://127.0.0.1:5080/v1/wallet -H "Authorization: Bearer $token"
```

```bash
curl -s http://127.0.0.1:5080/v1/wallet/movements -H "Authorization: Bearer $token"
```

A request that cannot be met says why, with a code: `NOT_ENOUGH_MONEY` for more than is in the wallet, `WALLET_FULL` for more than may be
in it, `INVALID_AMOUNT` and `AMOUNT_PRECISION` for amounts that are none, `INVALID_SHOP` for a name of no characters or more than 100,
`IDEMPOTENCY_KEY_REQUIRED` and `IDEMPOTENCY_KEY_REUSED` (the key was used for something else). Nothing is kept of a refused request, so it
may be asked again with the same key. `WALLET_BUSY` (503) means that too much happened to one wallet at the same moment; ask again.

## Settings

| Setting | Default | What it is |
|---|---|---|
| `Gateway__Wallet__Currency` | `INR` | The currency a wallet holds, one the gateway supports. |
| `Gateway__Wallet__MostItMayHold` | `200000` | The most a wallet may hold at any time, in that currency. |
| `Gateway__Wallet__SessionDays` | `30` | How many days an app stays connected to a wallet, 1 to 365. |
| `Gateway__Wallet__AppFolder` | empty | Where the app for browsers was built (`app/build/web`), for a gateway that is not in a container. Empty means the folder `wallet-app` beside the gateway's own files, where the container image has it. Without the app, `/wallet/` answers 404 and everything else works. |
| `Gateway__Wallet__SandboxRequestsPerMinute` | `30` | How often a minute one network address may open a test wallet, add test money or pay a test shop, 1 to 1,000 (then `TOO_MANY_REQUESTS`, 429). |

The gateway does not start with a setting that makes no sense. The ₹2,00,000 is my reading of today's monthly limit for visitors' wallets,
used here as the most one may hold; the lawyer and the issuer decide the real limits.

## How it is built

- **The rules are in one place.** `WalletBalance` (in the domain, with no I/O) decides what may happen to a balance, and gives out a
  `WalletMovement` for each change. `WalletPostings` says how a movement stands in the ledger:

  | Entry | Debit | Credit |
  |---|---|---|
  | `WALLET_MONEY_ADDED` | `assets:wallet_funds:<issuer>` | `liabilities:wallet_balances` |
  | `WALLET_PAYMENT` | `liabilities:wallet_balances` | `assets:wallet_funds:<issuer>` |

  What is owed to people is a liability and never revenue, and is kept apart from what customers pay merchants.
- **Two payments at the same moment** cannot spend the same money. A movement is saved only over the balance it was made from. If another
  was first, the service looks again: the money may be gone, or the other may have been the same request.
- **The database holds the same rules** (migration 040, in a schema of its own, `wallet`). A balance starts empty and is, when a transaction
  ends, what its last movement left. Movements continue one from another, are made once for a request, and are never changed or deleted. A
  movement cannot be saved without its entry in the ledger, nor may anything but a movement touch what is owed to people.
- **The session.** The token is `wls_` and 256 random bits. The gateway keeps only its SHA-256. The token opens this one wallet and nothing
  else: neither a merchant's nor a reviewer's part of the API takes it, and theirs open no wallet. `DELETE /v1/wallet/session` disconnects the app; the wallet and its
  money stay. A sandbox wallet has no other way in, so then nobody can open it again. Signing up and signing in are step 2.
- **The app decides nothing.** It shows what the gateway says and reads the wallet again after every movement. If no answer comes to a payment, it
  says that it does not know, and lets a person only try the same one again, with the same key. It keeps the token in memory only, and asks
  nobody but the gateway: no font, no script and no report goes anywhere else. More is in [app/README.md](../app/README.md).
- **A browser gets the app from the gateway,** at `/wallet/`, and so from the same address as everything the app asks for. The gateway gives out the app's own files
  and nothing else in their folder. It tells the browser that the page may run only the gateway's scripts, talk only to the gateway, and never be shown inside another
  site's page. The proxy sends the app compressed, about 3 MB the first time; after that the browser only asks whether it is still the same.
- **It is not a merchant's settlement wallet.** That is an address for crypto. The two share the word and nothing else.

## Known limits

- Whoever has the token has the wallet. There is no sign-up, no PIN and no way back to a wallet whose token is lost. So the app cannot open a
  wallet again after it was closed, and says so before anybody opens one.
- The app is there for Linux and for browsers. It has no name of its own yet and speaks only English. Every push is tried in Chrome; Safari and Firefox have not
  been tried yet.
- Money comes from nowhere and goes to no real shop.
- One currency, and one limit: what a wallet may hold at any time. What may be added in a month comes with adding money by card.
- Nothing can be sent back yet, neither by a shop nor to the card.
- Old test wallets stay. In memory they are gone when the gateway restarts; in PostgreSQL they are kept like everything else in the books.

## What comes next

1. **Done:** the balance and its books, and the app's first screen on Linux and the web.
2. Signing up: the person, passport and visa details, a check by staff, signing in, and a button that freezes the wallet.
3. Adding money with a foreign test card, with the rate and the fee shown first, and sending back what is left.
4. Paying a shop by its code, with a PIN, a receipt and refunds by the shop. The app for Android comes here.
5. Limits by the month, holds for review, disputes, alerts and the daily check; then iPhone, Windows and Mac.

## For your advisers, before any real money

- **[Lawyer]** What we may do beside a licensed issuer, and whether people may pay from our own app. Whether a wallet for visitors may be
  offered to people in other countries, and what we may say there. How long details of a passport and a visa may be kept, and by whom.
  Which limits apply to what a wallet may hold, take in a month and pay at once.
- **[Accountant]** How the money the issuer holds for people is shown, if at all, in our own books. GST on the fee for adding money and on
  the exchange rate. How the issuer's share is booked.
- **[Issuer]** Its rules for the app, the limits, the daily report we compare with our books, and what happens to money nobody claims.
