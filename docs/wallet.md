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

## What works today (steps 1 to 3)

| Part | What it does |
|---|---|
| The app | On Linux and in a browser, which gets it from the gateway: signing up and signing in, sending a passport and a visa, what is in the wallet, the latest movements, adding money with a test card, sending back what is left, paying a test shop, and freezing the wallet. Every screen says that nothing here is real. |
| Signing up | With an email address and a password of 12 characters or more. A code is mailed to the address, and the wallet is opened with it, so nobody gets one with an address that is not theirs. |
| Signing in | With the password, and then a new code from the mail. It lasts until the app is closed, or was not used for 30 minutes, and 12 hours at most. |
| A PIN | Six digits that the person chooses with their password. A phone they signed in on can be remembered, and then the PIN alone opens the wallet on it. Five wrong ones in a row block the PIN until they choose another one. Only the gateway can do this so far; the app gets it with paying by a shop's code. |
| Passport and visa | The person sends both numbers. A verification company (simulated) says whose they are. Staff see the person and both papers, compare them with what the company said, and approve or reject them. Money moves from then until the visa's last day has ended in India. |
| Freezing | In the app, or from any other device with only the address and the password. No money goes in or out, everybody who was signed in is signed out, and no phone opens it with the PIN any more. Only the person lifts it, after signing in. Staff can freeze a wallet as well, and lift only what they froze. |
| The balance | In rupees. It starts empty, changes only by a movement, and never goes below nothing. At most ₹2,00,000 fits in a wallet (a setting). |
| Movements | Money added, shops paid and money sent back, numbered 1, 2, 3 without a gap. They are never changed or deleted. |
| Adding money by card | With a foreign test card. The person first sees the exchange rate, the fee, the tax on it and what the card will be charged, and then gives the card, and the bank's code if it wants one. If the bank says no, the app says why, and another card can pay. |
| Sending back what is left | To the cards it came from, also after the visa has ended. The person first sees what each card gets and at which rate, and agrees to all of it or to nothing. No card gets more than it paid, and what no card paid stays in the wallet. |
| Money on its way | The wallet's page says what has left a card or the wallet and has not arrived yet, also when the app was closed in between, and why a card was not charged after all. |
| Test shops | Paid by asking for it. Shop codes, and the PIN with every payment, are what is being built now. |
| The books | Each movement is in the gateway's ledger with exactly its amount: what the issuer holds for people, and what is owed to them. |
| What staff do | On the [reviewer console](../README.md#reviewer-console) they see whose papers wait, find a person by their address, decide, and freeze. They see what somebody did with cards, and which card money has not arrived yet. It compares every wallet with the books. An email tells them of papers with something found that wait too long, and of card money that is stuck. |

## Try it

**In a browser:** start the gateway [in containers](../README.md#run-it-in-containers-behind-https), whose image has the app in it.
[app/README.md](../app/README.md) says how to get the app in a browser without containers, and on Linux as a program of its own.

1. Open <https://localhost/wallet/> and press "Sign up". Make up an address that ends in `@example.com`: the sandbox takes no real ones. It
   sends no mail either, so the app shows you the mail with the code.
2. Press "Enter passport and visa", then "Make both up for me", and send both numbers.
3. Now be the staff. Open <https://localhost/review>, go to "People with wallets", show the person, and approve the papers with a reason.
4. Back in the app, press "Check again" and then "Add money". Say how much, see what it costs, pick one of the cards to try, and pay.
5. Pay a test shop, and then send back what is left.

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

Add money with a test card. First ask what it costs. The answer has a `topUpId`, the `rate`, the `fee`, the `tax` on it, and what the card
will be `charged`, and holds for 10 minutes. Nothing is agreed to yet:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/top-ups -H "Authorization: Bearer $token" -H "Content-Type: application/json" \
  -d '{"amount": 5000, "currency": "GBP"}'
```

Then agree to it with one of the [test cards](#test-cards). The money is in the wallet when the `status` says `Added`:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/top-ups/<the topUpId>/card -H "Authorization: Bearer $token" -H "Content-Type: application/json" \
  -d '{"number": "4000008260000000", "expiryMonth": 12, "expiryYear": 2030, "securityCode": "123"}'
```

Pay a test shop. That needs an `Idempotency-Key`, a text of your own that stands for this one request: asked again with the same key, nothing happens
twice, and the answer is the movement that was made the first time.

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

Send what is left back to the card. First ask what it gets. The answer has an `offerId`, and says what leaves the wallet (`total`), what each card gets for
it (`parts`), and what no card has paid and so `stays`. Again, nothing is agreed to yet:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/send-backs -H "Authorization: Bearer $token"
```

Then agree to it. The card has its money when the `status` says `Returned`:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/send-backs/<the offerId>/confirm -H "Authorization: Bearer $token"
```

Choose a PIN, and have this computer remembered as if it were a phone. The answer to the second has a `secret`, shown this once:

```bash
curl -s -X PUT http://127.0.0.1:5080/v1/wallet/pin -H "Authorization: Bearer $token" -H "Content-Type: application/json" \
  -d '{"password": "mangoes in the monsoon", "pin": "908172"}'
```

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/phones -H "Authorization: Bearer $token"
```

From now on the secret and the PIN open the wallet, without the password and without a mail. The answer is like the one to signing in, with a new `token`:

```bash
curl -s -X POST http://127.0.0.1:5080/v1/wallet/phones/session -H "Content-Type: application/json" \
  -d '{"secret": "<the secret>", "pin": "908172"}'
```

Freeze it. This signs every token out, and the secret above opens nothing any more. To sign in again, ask `/v1/wallet/sign-in` the way you asked to sign up; `/v1/wallet/unfreeze` then lifts the freeze.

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

### Test cards

Any expiry date that is not over, and any three digits as the security code. Real cards are refused. The app shows this list where it asks for a card, and `GET /v1/wallet/top-ups/terms` gives it as well.

| Test card | What comes of it |
|---|---|
| `4000 0082 6000 0000` | From the United Kingdom: approved at once. |
| `4000 0084 0000 0001` | From the United States: approved at once. |
| `4000 0003 6000 0006` | From Australia: approved at once. |
| `4000 0027 6000 3184` | From Germany: its bank wants a code, `123456`, and then approves. |
| `4000 0082 6000 3178` | From the United Kingdom: its bank wants the code, and then says that there is too little money. |
| `4111 1111 1111 1111` | From India: not accepted. |

### When something is refused

The answer says why, with a code, and nothing happened.

| About | Codes |
|---|---|
| Signing up and in | `INVALID_EMAIL`, `PASSWORD_NOT_ALLOWED` (12 to 128 characters), `TEST_EMAILS_ONLY` in the sandbox. `SIGN_IN_FAILED` (401) for an address and a password that do not belong together. `CODE_NOT_VALID` for a wrong code; after five, or when it is too old, `CODE_NO_LONGER_WORKS`. `TOO_MANY_CODES` after six mails to one address in an hour. `SIGN_IN_PAUSED` for 15 minutes after five wrong codes in a row. `WALLET_EXISTS` when the address got a wallet in the meantime. |
| The PIN | `INVALID_PIN` for anything but six digits, which counts as no try. `PIN_TOO_EASY` for fewer than four different digits, or ones in a row like `123456`. `WRONG_PASSWORD` when it is chosen with another password. `WRONG_PIN`, which says how many tries are left, and then `PIN_BLOCKED`; `PIN_NOT_CHOSEN` before there is one. `PHONE_NOT_KNOWN` (401) on a phone that is not remembered, or not any more. `PIN_UNAVAILABLE` (503) when the gateway has no key for secrets, or not the right one. |
| Passport and visa | `INVALID_PASSPORT_NUMBER`, `INVALID_VISA_NUMBER`, `TEST_PEOPLE_ONLY` in the sandbox. `PAPERS_NOT_FOUND`, `UNDER_AGE`, `VISA_OVER`. `PAPERS_UNDER_REVIEW` or `PAPERS_ALREADY_APPROVED` when there is nothing to send. `TOO_MANY_PAPERS` after five times in 24 hours. `PAPERS_CHECK_UNAVAILABLE` when the company does not answer. |
| Money | `PAPERS_NOT_APPROVED`, `VISA_OVER` and `WALLET_FROZEN` while no money may move. `NOT_ENOUGH_MONEY` for more than is in the wallet, `WALLET_FULL` for more than may be in it. `INVALID_AMOUNT` and `AMOUNT_PRECISION` for amounts that are none, `INVALID_SHOP` for a name of no characters or more than 100. `IDEMPOTENCY_KEY_REQUIRED`, and `IDEMPOTENCY_KEY_REUSED` when the key was used for something else. |
| A card, before anything was asked of its bank | `CURRENCY_NOT_ACCEPTED`, `AMOUNT_TOO_SMALL`, `MONTHLY_LIMIT` for more than may still be added this month, and `WALLET_FULL`. `INVALID_CARD_NUMBER`, `INVALID_EXPIRY`, `INVALID_SECURITY_CODE`, `INVALID_CODE` for a code of no digits, `TEST_CARDS_ONLY` in the sandbox, `CARD_COUNTRY_NOT_ACCEPTED` for a card from India or from a country nobody knows. `OFFER_OVER` after 10 minutes, `TOP_UP_IN_PROGRESS` while another one is on its way, `TOO_MANY_CARD_TRIES` after ten in 24 hours. `PRICE_STALE` (503) when there is no fresh exchange rate; ask again. |
| A card, once its bank was asked | No error: the answer is the top-up with the `status` `NotTaken`, and a `reason` with a code and a sentence for the person. If the money was taken from the card but may not go into the wallet any more, for example because it was frozen in between, the status is `Returning` and then `Returned`. |
| Sending money back | `NOTHING_TO_SEND_BACK` when nothing in the wallet came from a card. `NOT_ENOUGH_MONEY` when some of it was spent since it was offered, and `OFFER_OVER` after 10 minutes: ask again. An offer that was asked for anew takes the place of the one before, which is not found any more (404). `WALLET_FROZEN`, and `PAPERS_NOT_APPROVED` when staff never approved the person, took that back, or have to look at them first. `PRICE_STALE` (503) as above. |
| Everything | `TOO_MANY_REQUESTS` or `TOO_MANY_ATTEMPTS` (429) for too many requests from one network address in a minute. `WALLET_BUSY` or `SIGN_IN_BUSY` (503) when too much happened at the same moment; ask again. |

## Settings

| Setting | Default | What it is |
|---|---|---|
| `Gateway__Wallet__Currency` | `INR` | The currency a wallet holds, one the gateway supports. |
| `Gateway__Wallet__MostItMayHold` | `200000` | The most a wallet may hold at any time, in that currency. |
| `Gateway__Wallet__AppFolder` | empty | Where the app for browsers was built (`app/build/web`), for a gateway that is not in a container. Empty means the folder `wallet-app` beside the gateway's own files, where the container image has it. Without the app, `/wallet/` answers 404 and everything else works. |
| `Gateway__Wallet__SandboxRequestsPerMinute` | `30` | How often a minute one network address may take a step of adding money by card or of sending it back, or pay a test shop, 1 to 1,000. |
| `Gateway__Wallet__CardCurrencies` | `USD,GBP,EUR,AUD,CAD` | The currencies a card can add money in, out of those the gateway has a price for. |
| `Gateway__Wallet__RefusedCardCountries` | `IN` | The countries whose cards add no money, as two-letter codes. A card whose country nobody knows adds none either. |
| `Gateway__Wallet__ExchangeMarginBasisPoints` | `100` | How much worse than the market rate a person's rate is, in hundredths of a percent, 0 to 2,000: when money is added, and again when it goes back. It is in the rate they are shown. |
| `Gateway__Wallet__FeeBasisPoints` | `200` | The fee for adding money, as a part of what goes into the wallet, in hundredths of a percent, 0 to 2,000. It comes on top, and so does the GST on it (`Gateway__Pricing__GstBasisPoints`). |
| `Gateway__Wallet__LeastAddedAtOnce` | `500` | The least that can be added at once by card. |
| `Gateway__Wallet__MostAddedInAMonth` | `200000` | The most that can be added in a calendar month (India's). Spending the money makes no new room. |
| `Gateway__Wallet__OfferMinutes` | `10` | How long what a person was shown holds, when they add money and when they send it back, and how long the bank has to agree to a card, in minutes, 1 to 60. |
| `Gateway__Wallet__MostCardTriesInADay` | `10` | How often a person can try a card in 24 hours, however it ends, 1 to 100. |
| `Gateway__Wallet__SignIn__CodeMinutes` | `10` | How many minutes a mailed code works, 1 to 60. |
| `Gateway__Wallet__SignIn__CodesPerHour` | `6` | How many codes are mailed to one address in an hour, 1 to 100. Signing up and signing in are counted apart. |
| `Gateway__Wallet__SignIn__SessionIdleMinutes` | `30` | Whoever does nothing for so long is signed out, 1 to 240. |
| `Gateway__Wallet__SignIn__SessionMaxHours` | `12` | Everybody is signed out after so long, 1 to 24. |
| `Gateway__Wallet__SignIn__MaxFailedAttempts` | `5` | How many wrong codes in a row pause signing in to a wallet, and how many wrong PINs in a row block the PIN, 1 to 100. |
| `Gateway__Wallet__SignIn__LockoutMinutes` | `15` | For how long, 1 to 1,440. |
| `Gateway__Wallet__SignIn__SignInAttemptsPerMinute` | `20` | How often a minute one network address may sign up, sign in, enter a code, choose a PIN, open a wallet with one or freeze a wallet without signing in, 1 to 1,000. |

The gateway does not start with a setting that makes no sense. The ₹2,00,000 is how we read today's monthly limit for visitors' wallets,
used here also as the most one may hold; the lawyer and the issuer decide the real limits. The fee, the margin and the countries are placeholders.

## How it is built

- **The rules are in one place.** `WalletBalance` (in the domain, with no I/O) decides what may happen to a balance, and gives out a
  `WalletMovement` for each change. `WalletPostings` says how a movement stands in the ledger:

  | Entry | Debit | Credit |
  |---|---|---|
  | `WALLET_CARD_CHARGED`, in the card's currency | `assets:wallet_funds:<issuer>` | `liabilities:wallet_card_money` |
  | `WALLET_MONEY_ADDED`: what goes into the wallet | `assets:wallet_funds:<issuer>` | `liabilities:wallet_balances` |
  | the same entry, when a card paid for it: its money is exchanged | `liabilities:wallet_card_money` | `assets:wallet_funds:<issuer>`, both in the card's currency |
  | the same entry: the fee, and the tax on it | `assets:receivable_from_wallet_issuer:<issuer>` | `revenue:wallet_fees` and `liabilities:wallet_gst_payable` |
  | `WALLET_CARD_RETURNED`, when a card's money may not go in | `liabilities:wallet_card_money` | `assets:wallet_funds:<issuer>` |
  | `WALLET_PAYMENT` | `liabilities:wallet_balances` | `assets:wallet_funds:<issuer>` |
  | `WALLET_SENT_BACK`: what leaves the wallet for a card | `liabilities:wallet_balances` | `assets:wallet_funds:<issuer>` |
  | the same entry: it is exchanged into the card's currency | `assets:wallet_funds:<issuer>` | `liabilities:wallet_card_money`, both in the card's currency |
  | `WALLET_CARD_RETURNED`, when the card has it | `liabilities:wallet_card_money` | `assets:wallet_funds:<issuer>` |

  What is owed to people is a liability and never revenue, and is kept apart from what customers pay merchants. Money that is on its way between a card and the
  wallet is owed too, in the card's currency (`liabilities:wallet_card_money`), so the books show when some of it is stuck. The issuer has the fee and the tax with the rest
  of the card's money, and owes them to the gateway.
- **Adding money by card** (`TopUp`, `TopUpService`) is an offer first: the amount in rupees, the fee, the tax, the rate and what the card pays, all fixed for ten minutes. The
  rate is the market's less the margin, rounded down, and the card's amount is rounded up. With the card the bank is asked, and with its code if it wants one. Only then is the
  money taken, and in one transaction put into the wallet. Before it is taken, the gateway looks once more whether it may go in; if that changes at the last moment, the card gets
  all of it back. Whatever stops halfway, a lost connection or a gateway that goes down, is taken up again by the sweep every few seconds, and the network is asked with the same
  key, so a card is never charged twice. The full card number goes to the card network and is written down nowhere: the gateway keeps its last four digits and its country.
- **Sending back what is left** (`SendBack`, `SendBackService`) is an offer first as well. What is left goes back to the cards that paid it, the last payment first, because card
  networks give money back for some months only. Each payment gets at most what it put into the wallet, and its card at most what it paid. The rate is that moment's: the market's
  plus the margin, rounded up, and what the card gets is rounded down. There is no fee, and the one for adding the money is not given back. When the person agrees, all of it leaves
  the wallet at once, so nobody can spend it as well; then the network is asked to give each card its part. What does not get there is asked for again, by the same sweep and with
  the same key, until it has.
- **Who gets it back.** Everybody whose papers were approved, also long after their visa. Nothing goes back out of a frozen wallet, nor to somebody whose approval staff took back,
  or whose last papers were a passport reported lost or belong to somebody on a sanctions list. Staff have to look at them first.
- **What staff see of card money.** With the person: what they added and sent back, the last first, with the rate, the fee, the card's last four digits and country, the card network's
  reference, and word for word what the app told them. And on a list of its own, of everybody: the money that has left one side and not arrived at the other. Staff only watch, since
  the gateway goes on by itself. An email tells them once some has waited 30 minutes to go in, or 60 to go back (`Gateway__Alerts__StuckPaymentAfterMinutes` and
  `Gateway__Alerts__RefundPendingAfterMinutes`), and the page marks it at the same moment.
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
- **The PIN** stands for the person with every payment. It is their own choice, except that easy ones are refused, and takes the password: whoever finds the app open on somebody's
  phone cannot make the PIN their own. Six digits are few. So a wrong one is counted before the answer goes out, also when many are tried at the same moment, the fifth in a
  row blocks the PIN, and no right one opens it after that. And what the gateway keeps of a PIN is encrypted with the
  [key for secrets](../README.md#merchant-accounts), which is not in the database: with a copy of the database alone, nobody can try out which one it is.
- **A phone that is remembered** keeps a secret of 256 random bits (`whp_…`), of which the gateway has only the SHA-256. With it, the PIN opens the wallet: one is something the
  person has, the other something they know. Without it nobody gets to try a PIN at all. At most five phones are remembered, and a sixth takes the place of the one from longest
  ago. Every freeze forgets them all, so a phone that is lost opens nothing once its owner has frozen the wallet from another one.
- **What is known about a person** is kept apart from the wallet and its movements: it has to go one day, and they have to stay. It is the address, the name, the nationality
  and the visa's last day, what was found, the last four characters of both numbers, and the verification company's reference. The whole numbers go to the company and are
  written down nowhere. Of the age the gateway learns only that somebody is 18 or older. The person never learns what was found, nor why staff decided as they did.
- **Asking the verification company.** It is asked before anything is locked, so freezing a wallet never waits for its answer. Each question costs money, so it gets
  only one at a time about each person, and at most five in 24 hours, not counting those it did not answer.
- **Staff always decide.** Only somebody who sees the papers and whoever holds them knows that they belong together. Every decision and every freeze by staff needs a reason,
  and is kept with who made it and when. Somebody on a sanctions list, or with a passport that was reported lost, cannot be approved by anybody.
- **The database holds the same rules** (migrations 040 to 047, in a schema of its own, `wallet`). A balance starts empty and is, when a transaction
  ends, what its last movement left. Movements continue one from another, are made once for a request, and are never changed or deleted. A
  movement cannot be saved without its entry in the ledger, nor may anything but a movement touch what is owed to people. A wallet is somebody's from the start. Money
  moves only while its owner's papers are approved, their visa runs and nobody froze it, also when a freeze comes at the same moment; only what goes back to a card may leave after
  the visa. Nothing but a card puts money into a wallet, and only once for each time it pays. What was taken from one is in the wallet, on its way back or in the books as owed, and
  what was agreed to never changes. No card gets more than it paid, whatever is asked for at the same moment, and what was offered together goes back together.
- **The app decides nothing.** It shows what the gateway says and reads the wallet again after every movement. If no answer comes to a payment, it
  says that it does not know, and lets a person only try the same one again, with the same key. It keeps the token in memory only, the password no longer
  than signing in takes and a card's details no longer than paying takes, and asks nobody but the gateway: no font, no script and no report goes anywhere else. More is in [app/README.md](../app/README.md).
- **A browser gets the app from the gateway,** at `/wallet/`, and so from the same address as everything the app asks for. The gateway gives out the app's own files
  and nothing else in their folder. It tells the browser that the page may run only the gateway's scripts, talk only to the gateway, and never be shown inside another
  site's page. The proxy sends the app compressed, about 3 MB the first time; after that the browser only asks whether it is still the same.
- **It is not a merchant's settlement wallet.** That is an address for crypto. The two share the word and nothing else.

## Known limits

- **Closing the app signs out,** and each start asks for the password and a code. The gateway can remember a phone that opens the wallet with a PIN; the app does not ask for it yet.
- Nobody is told by mail when a PIN is chosen or a phone remembered. A phone stays remembered until it is forgotten, the wallet is frozen or five others have come; its secret
  is not tied to the phone's hardware.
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
- Money comes from test cards, and goes to no real shop.
- The wallet has one currency. The exchange rate is made up in the sandbox, and nothing is exchanged. Who exchanges the money, and who keeps the margin, is for the issuer to say;
  the margin is not in our books.
- The name on the card is not asked for, so nobody notices when somebody uses another person's card.
- A bank that agreed to a payment the gateway then did not take is not told so. It lets go of the money by itself after some days.
- When the gateway starts again, the simulated card network has forgotten what it approved, and takes the gateway's word for it. Only somebody who was just asked for their
  bank's code has to begin again. A real network forgets nothing.
- **Adding money and sending it straight back costs about 4%:** ₹5,000 costs USD 61.01, and the card gets USD 58.41 of it back when the market has not moved. That is the fee, the tax on
  it, and the margin both ways.
- What no card paid stays in the wallet when its visa has ended: what the rupee has gained so much that a card would get more than it paid, and test money from before
  cards could be used.
- A shop cannot give money back yet.
- A real card network takes money back for some months only, and somebody's card may be gone by then. The simulated one always takes it. When one does not, staff are told, and have
  to help. They cannot record yet that somebody got their money in another way, so it stays on their list, and the gateway goes on asking.
- The gateway never gives up by itself on money that a card's bank agreed to. While it cannot take it, that person can use no other card, and only the email to staff says so.
- A month's limit counts what was added, and sending money back makes no new room in it.
- The test wallets of step 1, which were opened with one press for nobody, stay in the books. Nobody can open them any more, and no money moves in them.

## What comes next

1. **Done:** the balance and its books, and the app's first screen on Linux and the web.
2. **Done:** signing up, the passport and visa, a check by staff, signing in, and freezing the wallet.
3. **Done:** adding money with a foreign test card, with the rate and the fee shown first, and sending back what is left.
4. **Being built:** paying a shop by its code, with a PIN, a receipt and refunds by the shop. The app for Android comes here. The PIN and the phones that are remembered are
   there in the gateway.
5. Limits by the month, holds for review, disputes, alerts and the daily check; then iPhone, Windows and Mac.

## For your advisers, before any real money

- **[Lawyer]** What we may do beside a licensed issuer, and whether people may pay from our own app. Whether a wallet for visitors may be
  offered to people in other countries, and what we may say there. Who may check a person and their papers, and whether that may be our staff.
  How long details of a passport and a visa may be kept, by whom, and what has to be erased when somebody asks for it. What to do, and whom to tell,
  when somebody on a sanctions list or with a lost passport signs up. What a person has to be told, and agree to, before they send their papers.
  Which limits apply to what a wallet may hold, take in a month and pay at once. Whether taking cards from people in other countries needs a licence there,
  and whether the card has to be the person's own. Whether money that is left may go back at that day's rate, less a margin, and what a person has to be told about that before
  they add any. What happens to money that no card can take back, and to that of somebody whose approval was taken back or who is on a sanctions list.
- **[Accountant]** How the money the issuer holds for people is shown, if at all, in our own books. GST on the fee for adding money and on
  the exchange, both ways. How the margin in the rate and the issuer's share are booked. Whether the fee and the tax on it stay ours when money goes back.
- **[Issuer]** Its rules for checking people and for the app, the limits, the daily report we compare with our books, and what happens to money nobody claims.
