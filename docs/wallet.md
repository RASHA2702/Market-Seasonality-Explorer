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
- **Signing up starts at home and ends in India.** A person sends the numbers of their passport and visa before the trip. Staff see the person
  and both papers when they arrive, and only then can money go in or out, until the visa ends. Each person has one wallet.
- **One app** for Android, iPhone, Linux, the web, Windows and Mac, made with Flutter. A phone does everything. The other machines are for signing up,
  adding money and seeing the balance.
- **Not in it:** crypto, sending money to people, taking out cash, credit, and paying abroad for people who live in India.

## What works today (steps 1 and 2)

| Part | What it does |
|---|---|
| The app | On Linux and in a browser, which gets it from the gateway: signing up and signing in, sending a passport and a visa, what is in the wallet, the latest movements, adding test money, paying a test shop, and freezing the wallet. Every screen says that nothing here is real. |
| Signing up | With an email address and a password of 12 characters or more. A code is mailed to the address, and the wallet is opened with it, so nobody gets one with an address that is not theirs. |
| Signing in | With the password, and then a new code from the mail. It lasts until the app is closed, or was not used for 30 minutes, and 12 hours at most. |
| Passport and visa | The person sends both numbers. A verification company (simulated) says whose they are. Staff see the person and both papers, compare them with what the company said, and approve or reject them. Money moves from then until the visa's last day has ended in India. |
| Freezing | In the app, or from any other device with only the address and the password. No money goes in or out, and everybody who was signed in is signed out. Only the person lifts it, after signing in. Staff can freeze a wallet as well, and lift only what they froze. |
| The balance | In rupees. It starts empty, changes only by a movement, and never goes below nothing. At most ₹2,00,000 fits in a wallet (a setting). |
| Movements | Money added and shops paid, numbered 1, 2, 3 without a gap. They are never changed or deleted. |
| Test money and a test shop | Money is added and spent by asking for it. Cards, exchange rates, shop codes and a PIN come in later steps. |
| The books | Each movement is in the gateway's ledger with exactly its amount: what the issuer holds for people, and what is owed to them. |
| What staff do | On the [reviewer console](../README.md#reviewer-console) they see whose papers wait, find a person by their address, decide, and freeze. It compares every wallet with the books. An email reminds them of papers with something found that wait too long. |

## Try it

**In a browser:** start the gateway [in containers](../README.md#run-it-in-containers-behind-https), whose image has the app in it.
[app/README.md](../app/README.md) says how to get the app in a browser without containers, and on Linux as a program of its own.

1. Open <https://localhost/wallet/> and press "Sign up". Make up an address that ends in `@example.com`: the sandbox takes no real ones. It
   sends no mail either, so the app shows you the mail with the code.
2. Press "Enter passport and visa", then "Make both up for me", and send both numbers.
3. Now be the staff. Open <https://localhost/review>, go to "People with wallets", show the person, and approve the papers with a reason.
4. Back in the app, press "Check again". Add test money, and pay a test shop.

**Without the app,** by asking for what its buttons ask for: start the gateway as in [Run it locally](../README.md#run-it-locally), and sign
up. The answer has a `ticket`, and as `testMail` the mail with the code:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/sign-up -H "Content-Type: application/json" \
  -d '{"email": "maya@example.com", "password": "mangoes in the monsoon"}'
```

Send both back within 10 minutes. This opens the wallet and answers with a `token`, shown this once, which opens it from now on:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/session -H "Content-Type: application/json" \
  -d '{"ticket": "<the ticket>", "code": "<the 6 digits from the mail>"}'
```

```bash
token=<the token from the answer>
```

Send the numbers of a test passport and a test visa ([Test people](#test-people)), and then approve them on the console as above:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/papers -H "Authorization: Bearer $token" -H "Content-Type: application/json" \
  -d '{"passportNumber": "TEST00001", "visaNumber": "VISA00030"}'
```

Add test money, and pay a test shop. Each needs an `Idempotency-Key`, a text of your own that stands for this one request: asked again
with the same key, nothing happens twice, and the answer is the movement that was made the first time.

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/wallet/money \
  -H "Authorization: Bearer $token" -H "Idempotency-Key: my first money" -H "Content-Type: application/json" \
  -d '{"amount": 5000}'
```

```bash
curl -s -X POST http://127.0.0.1:5080/v1/sandbox/wallet/payments \
  -H "Authorization: Bearer $token" -H "Idempotency-Key: my first tea" -H "Content-Type: application/json" \
  -d '{"shop": "Test Tea Stall", "amount": 480.50}'
```

Read the wallet and its statement, the latest movement first:

```bash
curl -s http://127.0.0.1:5080/v1/wallet -H "Authorization: Bearer $token"
```

```bash
curl -s http://127.0.0.1:5080/v1/wallet/movements -H "Authorization: Bearer $token"
```

Freeze it. This signs the token out as well. To sign in again, ask `/v1/wallet/sign-in` the way you asked to sign up; `/v1/wallet/unfreeze` then lifts the freeze.

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/freeze -H "Authorization: Bearer $token"
```

### Test people

Make up a number, as with the published test cards. Its end says what comes of it. Any other number, even a real one, is refused and goes nowhere.

| A test passport is `TEST` and 5 digits. The last one | What comes of checking it |
|---|---|
| 1 to 4 | Nothing is found. Staff see the papers and approve them. |
| 5 | The person is under 18: refused at once. |
| 6 | The person holds a public office. That is no fault, but staff have to look at it. |
| 7 | The passport was reported lost. Staff can only reject it. |
| 8 | The person is on a sanctions list. Staff can only reject them. |
| 9 | The verification company does not answer. Nothing is kept, and the person can try again. |
| 0 | There is no such passport: refused at once. |

| A test visa is `VISA` and 5 digits. The last two | When it ends |
|---|---|
| 00 | Today |
| 01 to 98 | In as many days |
| 99 | It ended yesterday: refused at once. |

The same passport number is always the same person, who can have only one approved wallet.

### When something is refused

The answer says why, with a code, and nothing happened.

| About | Codes |
|---|---|
| Signing up and in | `INVALID_EMAIL`, `PASSWORD_NOT_ALLOWED` (12 to 128 characters), `TEST_EMAILS_ONLY` in the sandbox. `SIGN_IN_FAILED` (401) for an address and a password that do not belong together. `CODE_NOT_VALID` for a wrong code; after five, or when it is too old, `CODE_NO_LONGER_WORKS`. `TOO_MANY_CODES` after six mails to one address in an hour. `SIGN_IN_PAUSED` for 15 minutes after five wrong codes in a row. `WALLET_EXISTS` when the address got a wallet in the meantime. |
| Passport and visa | `INVALID_PASSPORT_NUMBER`, `INVALID_VISA_NUMBER`, `TEST_PEOPLE_ONLY` in the sandbox. `PAPERS_NOT_FOUND`, `UNDER_AGE`, `VISA_OVER`. `PAPERS_UNDER_REVIEW` or `PAPERS_ALREADY_APPROVED` when there is nothing to send. `TOO_MANY_PAPERS` after five times in 24 hours. `PAPERS_CHECK_UNAVAILABLE` when the company does not answer. |
| Money | `PAPERS_NOT_APPROVED`, `VISA_OVER` and `WALLET_FROZEN` while no money may move. `NOT_ENOUGH_MONEY` for more than is in the wallet, `WALLET_FULL` for more than may be in it. `INVALID_AMOUNT` and `AMOUNT_PRECISION` for amounts that are none, `INVALID_SHOP` for a name of no characters or more than 100. `IDEMPOTENCY_KEY_REQUIRED`, and `IDEMPOTENCY_KEY_REUSED` when the key was used for something else. |
| Everything | `TOO_MANY_REQUESTS` or `TOO_MANY_ATTEMPTS` (429) for too many requests from one network address in a minute. `WALLET_BUSY` or `SIGN_IN_BUSY` (503) when too much happened at the same moment; ask again. |

## Settings

| Setting | Default | What it is |
|---|---|---|
| `Gateway__Wallet__Currency` | `INR` | The currency a wallet holds, one the gateway supports. |
| `Gateway__Wallet__MostItMayHold` | `200000` | The most a wallet may hold at any time, in that currency. |
| `Gateway__Wallet__AppFolder` | empty | Where the app for browsers was built (`app/build/web`), for a gateway that is not in a container. Empty means the folder `wallet-app` beside the gateway's own files, where the container image has it. Without the app, `/wallet/` answers 404 and everything else works. |
| `Gateway__Wallet__SandboxRequestsPerMinute` | `30` | How often a minute one network address may add test money or pay a test shop, 1 to 1,000. |
| `Gateway__Wallet__SignIn__CodeMinutes` | `10` | How many minutes a mailed code works, 1 to 60. |
| `Gateway__Wallet__SignIn__CodesPerHour` | `6` | How many codes are mailed to one address in an hour, 1 to 100. Signing up and signing in are counted apart. |
| `Gateway__Wallet__SignIn__SessionIdleMinutes` | `30` | Whoever does nothing for so long is signed out, 1 to 240. |
| `Gateway__Wallet__SignIn__SessionMaxHours` | `12` | Everybody is signed out after so long, 1 to 24. |
| `Gateway__Wallet__SignIn__MaxFailedAttempts` | `5` | How many wrong codes in a row pause signing in to a wallet, 1 to 100. |
| `Gateway__Wallet__SignIn__LockoutMinutes` | `15` | For how long, 1 to 1,440. |
| `Gateway__Wallet__SignIn__SignInAttemptsPerMinute` | `20` | How often a minute one network address may sign up, sign in, enter a code or freeze a wallet without signing in, 1 to 1,000. |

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
- **Whose wallet it is.** Everybody signs in with an email address and not with a phone number: a visitor's Indian number ends some time after the
  trip, and their own may not work in India. An address counts once the code mailed to it has come back. Whoever signs up with an address that has a
  wallet already gets the same answer as everybody else, and only the mail says so. Signing in fails in the same words, and after as long, whether
  the address or the password is wrong. So a stranger cannot find out who has a wallet.
- **Wrong passwords and wrong codes.** Wrong passwords are counted, but never lock a person out, or any stranger could do that to them. Five wrong codes in a row
  pause signing in for 15 minutes: they take somebody who knows the password. Freezing works even then.
- **The session.** A token is `whs_` and 256 random bits. The gateway keeps only its SHA-256, as it does for codes and their tickets, and a password only as a slow hash
  (PBKDF2). The token opens this one wallet and nothing else: neither a merchant's nor a reviewer's part of the API takes it, and theirs open no wallet.
- **What is known about a person** is kept apart from the wallet and its movements: it has to go one day, and they have to stay. It is the address, the name, the nationality
  and the visa's last day, what was found, the last four characters of both numbers, and the verification company's reference. The whole numbers go to the company and are
  written down nowhere. Of the age the gateway learns only that somebody is 18 or older. The person never learns what was found, nor why staff decided as they did.
- **Asking the verification company.** It is asked before anything is locked, so freezing a wallet never waits for its answer. Each question costs money, so it gets
  only one at a time about each person, and at most five in 24 hours, not counting those it did not answer.
- **Staff always decide.** Only somebody who sees the papers and whoever holds them knows that they belong together. Every decision and every freeze by staff needs a reason,
  and is kept with who made it and when. Somebody on a sanctions list, or with a passport that was reported lost, cannot be approved by anybody.
- **The database holds the same rules** (migrations 040 to 043, in a schema of its own, `wallet`). A balance starts empty and is, when a transaction
  ends, what its last movement left. Movements continue one from another, are made once for a request, and are never changed or deleted. A
  movement cannot be saved without its entry in the ledger, nor may anything but a movement touch what is owed to people. A wallet is somebody's from the start. Money
  moves only while its owner's papers are approved, their visa runs and nobody froze it, also when a freeze comes at the same moment.
- **The app decides nothing.** It shows what the gateway says and reads the wallet again after every movement. If no answer comes to a payment, it
  says that it does not know, and lets a person only try the same one again, with the same key. It keeps the token in memory only, and the password no longer
  than signing in takes, and asks nobody but the gateway: no font, no script and no report goes anywhere else. More is in [app/README.md](../app/README.md).
- **A browser gets the app from the gateway,** at `/wallet/`, and so from the same address as everything the app asks for. The gateway gives out the app's own files
  and nothing else in their folder. It tells the browser that the page may run only the gateway's scripts, talk only to the gateway, and never be shown inside another
  site's page. The proxy sends the app compressed, about 3 MB the first time; after that the browser only asks whether it is still the same.
- **It is not a merchant's settlement wallet.** That is an address for crypto. The two share the word and nothing else.

## Known limits

- **Closing the app signs out,** and each start asks for the password and a code. A PIN on the phone comes in step 4.
- **There is no way back in without the password,** and none for somebody who lost their address. Staff would take back the approval of the old wallet, and approve the person
  for a new one; what is in the old one cannot be moved yet.
- **In the sandbox the code is shown in the app,** so it is no real second check there. A real mailer has to be connected before a real person signs up.
- Nobody is told by mail when staff decide or freeze a wallet: the person sees it in the app.
- Whoever knows somebody's password can freeze their wallet, and can pause their signing in with wrong codes. A stranger who signs up with somebody's address over and over can
  use up the six codes an hour that address gets for signing up.
- How often the verification company is asked is limited for each person, not for everybody together, and signing up again is easy. Before a real company is connected, which
  charges for every question, there has to be a limit for all as well.
- A visa that was extended can be sent only after the old one has ended. If a visa ends while its papers still wait, staff have to reject them before the person can send newer ones.
  The visa's last day is taken as the end of the stay.
- Nothing that is known about a person can be erased yet. That needs the lawyer's answer on how long it has to be kept.
- The app is there for Linux and for browsers. It has no name of its own yet and speaks only English. Every push is tried in Chrome; Safari and Firefox have not
  been tried yet.
- Money comes from nowhere and goes to no real shop.
- One currency, and one limit: what a wallet may hold at any time. What may be added in a month comes with adding money by card.
- Nothing can be sent back yet, neither by a shop nor to the card. So what is left in a wallet when its visa ends stays there.
- The test wallets of step 1, which were opened with one press for nobody, stay in the books. Nobody can open them any more, and no money moves in them.

## What comes next

1. **Done:** the balance and its books, and the app's first screen on Linux and the web.
2. **Done:** signing up, the passport and visa, a check by staff, signing in, and freezing the wallet.
3. Adding money with a foreign test card, with the rate and the fee shown first, and sending back what is left.
4. Paying a shop by its code, with a PIN, a receipt and refunds by the shop. The app for Android comes here.
5. Limits by the month, holds for review, disputes, alerts and the daily check; then iPhone, Windows and Mac.

## For your advisers, before any real money

- **[Lawyer]** What we may do beside a licensed issuer, and whether people may pay from our own app. Whether a wallet for visitors may be
  offered to people in other countries, and what we may say there. Who may check a person and their papers, and whether that may be our staff.
  How long details of a passport and a visa may be kept, by whom, and what has to be erased when somebody asks for it. What to do, and whom to tell,
  when somebody on a sanctions list or with a lost passport signs up. What a person has to be told, and agree to, before they send their papers.
  Which limits apply to what a wallet may hold, take in a month and pay at once. What happens to money that is left when a visa ends.
- **[Accountant]** How the money the issuer holds for people is shown, if at all, in our own books. GST on the fee for adding money and on
  the exchange rate. How the issuer's share is booked.
- **[Issuer]** Its rules for checking people and for the app, the limits, the daily report we compare with our books, and what happens to money nobody claims.
