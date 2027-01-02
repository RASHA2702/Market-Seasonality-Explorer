# Change log

## Under way — People's wallets, fourth step: paying a shop by its code

- **A PIN** ([docs/wallet.md](docs/wallet.md)). A person chooses six digits with their password (`PUT /v1/wallet/pin`); payments will ask for them. Easy ones such as `123456` are
  refused. Five wrong ones in a row block the PIN until they choose another one.
- **Phones that are remembered.** A phone somebody signed in on can keep a secret (`POST /v1/wallet/phones`), and then the PIN alone opens the wallet on it. Every freeze
  forgets all phones. Staff see whether there is a PIN that works and on how many phones it opens the wallet, and never the PIN.
- **`Gateway__Secrets__Key` guards the PINs too,** so a gateway that keeps its data in PostgreSQL needs it for more than merchants: without it nobody can choose a PIN or use
  one. If it is lost, everybody chooses a new one.
- **Migration 047.** The database holds the same rules: a blocked PIN stays blocked, and no phone is remembered without a PIN that works or once everybody was signed out.

## 2027-01-02 — People's wallets, third step: adding money with a foreign card

- **The gateway can add money by card** ([docs/wallet.md](docs/wallet.md)), with foreign test cards only. A person asks what it costs and sees the exchange rate, the fee, the
  tax on it and what the card will be charged, which holds for ten minutes. Then they give the card, and the bank's code if it wants one. Cards from India are refused, as is
  more than ₹2,00,000 in a month.
- **Money is never lost on the way.** It is taken from the card only if it may go into the wallet at that moment. If that changes just then, all of it goes back to the card.
  What stops halfway is finished by a sweep, and the books name the money that is neither here nor there.
- **What is left can go back to the cards it came from,** also after the visa has ended. A person asks what each card gets and at which rate, and agrees to all of it or to nothing.
  It leaves the wallet at once and is then given to the cards; what a network does not take at first is tried again until it does. No card gets more than it paid. There is no fee
  for this, but the one for adding the money is not given back, and the rate has a margin both ways: adding ₹5,000 and sending it straight back costs about 4%.
- **The app has pages for both.** "Add money" shows what the card pays, the fee, the tax and the rate before it asks for a card, and lets another card pay when a bank says no.
  "Send back what is left" shows what each card gets. The wallet's page says what is still on its way, also when the app was closed in between: `GET /v1/wallet` has it as `cardMoney`.
  When no answer comes, the app says that it does not know, and asks about the same payment again, never for a second one. The button that added test money is gone.
- **Only a card puts money into a wallet.** `POST /v1/sandbox/wallet/money`, which added test money from nowhere, is gone, and the database refuses such money whoever asks for it. What
  a wallet has from before stays, can be spent, and goes back to no card.
- **Fixed: using the app with the keyboard alone.** In a wide window the Tab key could get stuck between two buttons. And when the button somebody had pressed went grey or went
  away, the keyboard moved on to another one by itself, so that pressing Enter twice could sign them out. Now the Tab key goes through one half of the page and then the other, and
  Enter does nothing until somebody has gone to a button. In the number of a card the Delete key no longer stops at the spaces.
- **Staff see card money, and are told when it is stuck.** The reviewer console shows what a person did with cards: the rate, the fee, where it stands, and what the app told them. A
  new list has the money that has left one side and not arrived at the other. An email reports what has waited 30 minutes to go in, or 60 to go back, and the page marks it.
- **What staff open on the reviewer console stays open.** When the page was refreshed, a history or a merchant's answer closed while somebody was reading it. Now each part stays as
  they left it until they sign out.
- **Migrations 044, 045 and 046.** The database holds the same rules: one top-up at a time for each wallet, what was agreed to never changes, nothing counts as added or sent back without
  its movement and its books, what was offered together goes back together, and money is added only with a card that paid for it.
- **Fixed: the console's list of alert emails** called payments in crypto, payout accounts, merchants' businesses and passports only "other problems". Every kind has a name now.
- **A restart no longer leaves card money stuck in the sandbox.** The simulated card network keeps its payments in memory only. For one from before the API started again it now takes the
  gateway's word, so a refund to a card goes through, and money that was half way into a wallet gets there or goes back.

## 2026-12-29 — People's wallets, second step: signing up, a check by staff, and freezing

Every wallet now belongs to a person ([docs/wallet.md](docs/wallet.md)). Made-up people only: the sandbox takes no real address, passport or visa, and
sends no mail. The app shows what would have been mailed.

- **Signing up and signing in.** With an email address and a password, and then a code that is mailed. A code works once, for 10 minutes. Strangers cannot find
  out who has a wallet, and cannot lock anybody out of one with wrong passwords. Whoever does nothing for 30 minutes is signed out.
- **A passport and a visa before any money moves.** The person sends both numbers, a verification company (simulated) says whose they are, and staff who see the
  person and both papers approve or reject them, with a reason. Money goes in and out from then until the visa ends. Each person has one approved wallet. Nobody
  under 18, on a sanctions list or with a passport that was reported lost can have one.
- **Freezing.** In the app, or from any other device with only the address and the password when the phone is gone. No money moves, and everybody who was signed in is
  signed out. Staff can freeze a wallet too. Only whoever froze it lifts it.
- **The gateway keeps little about a person:** never the whole number of a passport or a visa, nor how old somebody is. What it keeps is apart from the wallet's books.
- **The app** has screens for all of this, on Linux and in a browser: signing up and in, the code, the passport and the visa, waiting, refused, frozen, and a visa that has ended.
- **The reviewer console** has a section "People with wallets", with whoever waits longest first, and finds a person by their address. An alert email names a wallet
  whose papers have waited 18 hours if something was found about them, and never says who or that.
- **The one-press test wallets are gone,** and with them `POST /v1/sandbox/wallets`. The ones there are stay in the books, but nobody can open them any more.
- **Migrations 041 to 043.** The database holds to the same rules: no movement is saved while papers are not approved, a visa is over or a wallet is frozen, also
  when a freeze comes at the same moment as a payment, and no wallet is opened for nobody.
- **CI signs somebody up on every push** on the container stack, through the HTTPS proxy, up to their first payment (`deploy/wallet-test.py`), and has them sign in again on a
  gateway that runs on the restored backup.
- **Fixed: what a screen reader found in the app in a browser.** Flutter keeps a second, hidden set of the fields for password managers, which were read out without a name.
  The words "Opening the app" stayed on the page after it had opened.
- **Fixed: checks sent at the same moment.** The verification company gets only one question at a time about each person and about each merchant's business. Requests sent all at once
  could each reach it before the first counted as a try, whatever the limit for a day.
- **Known limits:** there is no way back in without the password, nobody is told by mail about a decision or a freeze, closing the app signs out, and nothing known about a
  person can be erased yet. The full list is in [docs/wallet.md](docs/wallet.md#known-limits).

## 2026-12-29 — People's wallets, first step: the app's first screen

- **An app for people, for Linux and browsers, from one code** (`app/`, made with Flutter). It opens a test wallet, shows what is in it and the
  latest movements, adds test money and pays a test shop. A line at the top of every screen says that nothing here is real.
- **It never guesses about money.** After every movement it reads the wallet again from the gateway. If no answer comes to a payment, it says that it
  does not know, and lets a person only try the same one again, which the gateway makes once. Nobody can start another one before the app has
  seen what became of the first.
- **It says how to read the numbers.** Amounts are written as in India (₹1,50,000.00), and where that differs from what a visitor is
  used to, the app says so.
- **Everybody can use it:** with the keyboard alone, with a screen reader, with letters twice as large, on a phone 320 points wide, in light and in
  dark colours, and without movement if the device asks for that. Tests hold it to that.
- **It asks nobody but the gateway.** Its font is part of it, and nothing is loaded from or reported to anybody else.
- **Browsers get it from the gateway,** at `/wallet/`. The container image has the app in it; for a gateway without a container a setting says where the app is
  (`Gateway__Wallet__AppFolder`). Its page may run only the gateway's scripts and talk only to the gateway. The proxy sends the app compressed, about 3 MB,
  and once: after that the browser only asks whether it is still the same.
- **CI tries it on every push:** a job of its own gets the exact version of Flutter the app is made with, checks the code, runs the tests and builds the app
  for Linux. The browser tests open the app in Chrome as the gateway gives it out, also as an older phone gets it, and the check of the container stack
  asks for it through the proxy.
- **Known limits:** the wallet is gone when the app is closed, since there is no sign-in yet; the app has no name of its own and speaks only English; it
  has been tried in Chrome only.

## 2026-12-28 — People's wallets, first step: the balance, its books and the API

The start of an app in which people keep money in one country and spend it in another ([docs/wallet.md](docs/wallet.md)). First come visitors to
India, with a balance in rupees. Test money and made-up people only; the app's first screen is next.

- **A balance that is always right.** It starts empty, changes only by a numbered movement, never goes below nothing and never above the
  most it may hold (₹2,00,000, a setting). Two payments at the same moment cannot spend the same money, and a request sent twice is one movement.
- **Every movement is in the ledger** with exactly its amount: what the company that issues the wallet holds for people, and what they are owed. The
  database refuses a movement without its entry, an entry without its movement, and any change to either.
- **An API for the app:** open a test wallet, read it and its statement, add test money, pay a test shop, disconnect
  (`/v1/sandbox/wallets`, `/v1/wallet`, `/v1/sandbox/wallet`). Its token opens that one wallet and nothing else of the gateway.
- **Staff see whether the wallets add up.** The console has a tile "People's wallets", and `GET /v1/review/ledger/balances` says more under `wallets`.
- **Migration 040** adds the schema `wallet`.
- **Known limits:** whoever has a wallet's token has the wallet, since there is no sign-up yet, and a lost token cannot be replaced; no cards, no
  exchange rates, no real shops, and no company that issues wallets is connected.

## 2026-12-28 — M6, fifth part: a new merchant, from invitation to first payment

- **The merchant's page is opened in a real browser on every push.** New tests start the gateway and Chrome, and use the page as a merchant
  does: they set up a sign-in with the link from staff, find their way around, refund, answer disputes, add and stop wallets and accounts,
  and read the statement. They also do what goes wrong: an answer that gets lost, one that comes too late, a session that ended, and a
  page left alone for 30 minutes, after which nothing of the merchant may be left in it. They need Google Chrome, or
  `GATEWAY_TEST_BROWSER` with the path of another Chrome, Chromium or Edge.
- **A new merchant is taken on in three browsers on every push:** staff open its account and make the link, the merchant sets up its sign-in,
  its business, its wallet and its API key, staff activate it, its server asks for a payment and a customer pays it. Nobody changes a setting.
- **The same through the HTTPS proxy, on the containers that would run on a server** (`deploy/onboarding-test.py`). The check fails if the API
  had to restart on the way, or if a password, key, sign-in link, payment link or session of the merchant stands in any container's log.
- **A backup has to bring the merchant back.** After the restore, CI starts a second gateway on the restored copy. The merchant must be able to
  sign in there with the same password and authenticator app, find its payment and use its API key.
- **Every page has to fit and to be readable.** The same tests measure the merchant's page, the reviewers' console and the pages customers pay
  on, at the width of a desk, a phone and a small phone: nothing may run over an edge, and every text needs enough contrast in light and in
  dark colours.
- **Fixed: what ran over the edge of a phone.** A long name or ID with nothing in it to break it at did so on all of these pages, and on the
  smallest phones so did the two buttons that try out a bank transfer in the sandbox.
- **Fixed: long labels and badges on a small phone.** With a font wider than most, some in the reviewers' console and on the merchant's page
  still did. Machines have different fonts, so the tests now measure every page a second time with its letters set further apart.

## 2026-12-25 — M6, fourth part: the merchant's dashboard

- **A merchant sees its money on its own page.** Home says what the gateway holds for it, what it owes, when the next payout is due and which
  disputes wait for an answer, and before the first payment what is still missing. Payments has orders and payments in crypto in one list,
  newest first, and finds one by its ID or the customer's. The statement covers any days, up to a year at once.
- **And it can act there.** It refunds a payment, all or part, up to an amount the page works out; answers or accepts a dispute before its
  deadline; and adds or withdraws the wallets and accounts it is paid on. Whatever cannot be taken back is asked once more.
- **The same rules as with an API key.** The page and the merchant's server go through the same code, so the same limits hold across both.
  Only the server takes payments. A suspended merchant still refunds, answers disputes and reads everything.
- **Fixed: a refund that was not made.** An `Idempotency-Key` stood for the body of a request only. A refund of one payment, sent with a key used
  before for the same refund of another payment, was answered with that other refund, and nothing was refunded. A key now stands for the
  address as well; using it for something else is refused (`IDEMPOTENCY_KEY_REUSED`). Keys used before the change still replay their answer.
- **Fixed: customers' payment links in the proxy's logs.** The access log hid the link in the address of a request, but not in the answer that
  sends the browser back to the page after each payment. And when the API could not be reached, the log of errors held the address in full.
  Now no log holds a link, however it is written and wherever it stands, nor what a merchant searched for. **Logs written before keep what
  they hold; delete them:** a link shows its order's amount and state, and lets whoever has it pay while the order is open.
- **Fixed: two colours that were hard to read** on the merchants' page and the console: green badges in light colours, red buttons in dark ones.
- **New in the API:** `/v1/account/balance`, `/statement`, `/payments`, `/payments/{id}`, `/payments/{id}/refunds`, `/refunds`, `/disputes`,
  `/settlement/wallets` and `/payout-destinations`, for a signed-in merchant.
- **Migration 039** adds an index for a merchant's list of refunds.
- **Known limits:** the gateway does not keep whether a person or the merchant's server made a refund or changed a wallet; no new code is asked
  for before money goes somewhere else; a payment made before a wallet is withdrawn is still paid out to it; what a merchant wins back in a
  dispute after it was taken out of a payout counts against what it owes next and is not paid out by itself.

## 2026-12-23 — A payout is on record for the account it went to

- **The record names the account that got the money.** The payout network could take a payout in rupees while its answer got lost. If the
  payout was then sent to another account, the network rightly paid only the first one, but the gateway recorded the second. Now the
  network's answer says which account its payout goes to, and that one is recorded. Nothing was ever paid twice.
- **A reviewer is told when a decision could not be carried out.** If the network had already taken the payout for another account, the
  gateway records that payout, follows it, and refuses the decision (`PAYOUT_ALREADY_SENT`). If the bank sends it back, the reviewer can
  decide again.
- **Nobody is told "not sent" when nobody can know.** When the network does not answer, the reviewer's message, the urgent alerts and the
  console now say that it has not confirmed a payout. A merchant who is paid by hand at that point could be paid twice.
- **The log names the reviewer and the decision** when the network did not answer, or the reviewer closed the page before it did.
  Before, that left no trace.
- **For a real adapter:** `docs/partner-integration.md` says what the payout network's answer has to contain, and what to ask a partner about
  repeated requests.
- **Known limits:** if the merchant withdraws the account right after the network took such a payout, the gateway finds it only when a
  reviewer sends the payout to another account. Until then the daily reconciliation reports it, with an urgent alert.
- **Nothing changes in the sandbox by itself:** its simulated network always answers. No migration is needed.

## 2026-12-23 — A partner that is slow to answer cannot stop the gateway

- **A partner's timeout is no longer taken for an order to stop.** An HTTP client reports its own timeout in the same way as a
  cancelled request. The background work would have taken the first such timeout for a shutdown, and the whole API would have stopped with
  it. Now only a real stop ends a background job. Anything else is logged, and the next pass runs as usual.
- **The rest of the gateway treats it like any partner that does not answer.** One payment, order, refund or bank credit that times out
  does not keep the ones behind it waiting; it is tried again on the next pass. A refund a merchant asked for stays pending instead of
  ending in an error that invites a second one. A screening that times out leaves the payment or the wallet to a person, and a check
  somebody waits for answers "try again later".
- **A customer who leaves, or a gateway that is stopping, is still not a failure:** nothing is decided about the payment, and the next
  pass goes on with it.
- **The rule for a real adapter** is in `docs/partner-integration.md` and on every partner port: a partner that does not answer in time is a
  `TimeoutException`, never an `OperationCanceledException`.
- **Nothing changes in the sandbox:** its simulated partners never reported a timeout that way.
- **Checked by breaking it on purpose:** the numbers are in the commit messages.

## 2026-12-23 — M6, third part: a merchant's business is checked before it takes payments

- **No payments without a verified business.** On its page a merchant sends the number its business is registered under, and a
  verification company says what it knows about it. In the merchant's own name with nothing found, the business is verified at once.
  Otherwise a reviewer approves or rejects it on the console, with a reason. A business on a sanctions list, or whose owner is, can never
  be approved.
- **Activating a merchant, resuming it and the higher limits need it,** in the code and in the database. An approval can be taken back once
  the merchant is suspended (or not active yet) and on the standard limits.
- **All of it is simulated.** Only eight published test businesses (`TESTBIZ0001` to `TESTBIZ0008`) can be checked. Any other number is
  refused before it goes anywhere, so that nobody sends a real one. No papers are asked for.
- **Little is kept, and little is told.** The gateway keeps the last four characters of the number, the registered name, what was found, the
  company's reference and every decision. The merchant sees whether its business is being looked at, verified or not accepted, and never why.
- **The console says who needs something:** businesses to decide about, and merchants that are ready to activate. An email goes out when a
  business has waited 18 hours (`ReviewWarnAfterHours`).
- **Merchants that take payments already go on.** One that is suspended needs a verified business to come back. Merchants in the settings
  are not checked by the gateway.
- **New in the API:** `POST /v1/account/business`, `POST /v1/review/merchants/{clientId}/business/{checkId}/approve`, `/reject` and
  `/revoke`, and `business` in the answers about a merchant.
- **Migrations 037 and 038** keep the checks, and refuse what the code refuses.
- **Known limits:** nothing repeats a check later; a new name for the merchant is not compared with its business; the gateway does not say
  when two merchants send the same business; the merchant is not told of a decision, its page shows it.

## 2026-12-23 — M6, second part: merchants sign in and look after their own settings

- **A merchant is taken on from the console, without a setting or a restart.** The reviewer console has a section for merchants: open an
  account, make a link to set up the sign-in, activate, suspend and resume, change the name, the limits and the terms, revoke a key, and
  read the whole history. Every decision needs a reason, as in the API.
- **A merchant has a page of its own** (`/merchant`), for a phone or a computer. With the link staff made, which works once and for 7
  days, it chooses a password and adds the account to an authenticator app. It then makes and revokes its API keys (each shown once, five
  in use at most), says where its notifications go and is shown the secret they are signed with, and sets the address the payment page
  sends customers back to.
- **An API key cannot do any of this,** so a stolen key cannot make another key or send the notifications elsewhere. The other way round, a
  merchant's session does not work on the payment endpoints.
- **One sign-in, two kinds of people.** Reviewers and merchants sign in by the same rules: a password, a code that works once, sessions
  that end. Unlike a reviewer's, a merchant's sign-in is never paused by wrong passwords: its ID is no secret, and anyone could otherwise
  keep it out. They are counted and shown to it instead. The page is open to the internet, so only some passwords are checked at once and
  a flood of attempts leaves payments running.
- **New setting to make: `Gateway__Secrets__Key`** (32 random bytes in base64: `openssl rand -base64 32`). It encrypts what the gateway must
  read back for these merchants, their authenticator keys and webhook secrets, so that a copy of the database does not give them away. It
  can be replaced step by step without losing anything. No link can be made before it is set, except in memory.
- **Notifications to an address a merchant chose go only to the public internet.** The gateway looks the name up itself at each connection
  and refuses an address inside its own network. Notifications are now sent side by side, so a slow address no longer holds up the others;
  `LeaseSeconds` must be 30 more than `SendTimeoutSeconds`, and no longer grows with the batch.
- **Migrations 035 and 036** keep the links, sign-ins, sessions, their log and the webhooks, and refuse what the code refuses.
- **Known limits:** one sign-in for a merchant and no recovery codes; whoever has an unused link can set up the sign-in; reloading the page
  signs the merchant out; the balance, payments and refunds are not on the page yet; nothing checks the merchant's business yet.

## 2026-12-22 — M6, first part: merchants the gateway keeps itself

- **A merchant can be added without editing settings or restarting.** A reviewer opens its account through the API
  (`/v1/review/merchants`). The account takes no payments until a reviewer activates it, and can be suspended and resumed. The
  reviewer also sets its name, its limits, its fees and its payout schedule. Every change needs a reason, counts from the next request
  on, on every instance, and is kept in the merchant's history with who made it and when.
- **Only an active merchant takes payments.** While a merchant is suspended it gets no new quotes, orders or payments in crypto, and the
  checkout page of an order it made earlier says that it cannot take payments and offers no way to pay. What had already begun goes
  on and is settled as usual, and the merchant can still read everything, refund its customers and answer disputes.
- **API keys of its own.** The gateway can make, recognise and revoke a merchant's API keys (`gwk_test_...`). It keeps a key's hash and
  last four characters, never the key; staff can revoke one and cannot make or see one. The merchant's own page for them comes next.
- **Merchants in the settings work as before.** The two kinds never share an ID, and the API does not start when its settings name a
  merchant it already keeps. Everything in the gateway that needs to know something about a merchant now asks one place.
- **Migration 034** keeps the accounts, their history and the API keys, and refuses what the code refuses.
- **Corrected afterwards:** when two reviewers opened the same ID at the very same moment, one of them could get a server error instead
  of being told that the ID is taken, and when two instances first started on a new database at the same moment, one could stop.
  Nothing was ever kept twice. Whoever gives out an ID now takes turns with everyone else who does.
- **The nightly backup check covers every table that must not lose a row.** It compared row counts for a fixed list of eight tables that
  had not grown with the gateway, so a copy that lost, say, a merchant's history would have passed. It now asks the database which
  tables may never have a row deleted (32 today), compares them all, and fails when the copy does not protect the same ones.
- **Known limits:** an account opened here cannot be used from outside yet, because only the merchant can make an API key, on a sign-in
  that is the next part; its webhook and return address come with it. Nothing checks the merchant's business yet: activating an
  account is the reviewer's own word. Accounts cannot be closed, the list shows every merchant at once, and the console has no page
  for merchants.

## 2026-12-22 — M5, last part: all four payment methods checked together

- **The container check pays by netbanking and bank transfer too.** CI starts the real image behind the HTTPS proxy with PostgreSQL,
  pays an order by each on the hosted page (a wrong transfer first, which must go back), backs the database up, restores it and
  compares the payments and transfers in the copy.
- **The console names every way to pay.** A held payment was described as paid "by card or UPI, or in crypto", and only a card or UPI
  payment as one that can be refunded at once; both are true of any payment in rupees. A test fails if a method is added and the page
  does not name it.
- **One stuck bank transfer is one problem.** The last real run found that a transfer that could not be completed was reported twice,
  and that one of the two said the gateway gives an approval up after 24 hours. It never gives up money that has already arrived, so
  that alert now leaves bank transfers to the one that reports their money.
- **Documents:** milestone M9 is no longer called in progress; the plan's table of directions, the decision on payment methods and the
  architecture's list of what is not built say what is true now.
- **Known limits of M5:** no real bank is reached; NEFT's half-hour batches rarely fit the 15 minutes a customer has; RTGS carries
  ₹2,00,000 and more, above the cap on one payment, so it cannot be used until the caps are raised; the sandbox networks forget when
  the API restarts.

## 2026-12-22 — M5, fourth part: bank transfers in the console, alerts and the daily check

- **The console shows bank transfer money** the gateway has not finished with (not matched yet, paying a payment not completed,
  or waiting to go back) and the money sent back last, with the bank's references. Reviewers can read it, not act on it.
- **Alerts report it when it waits too long:** urgently for a customer's money not matched, or its payment not completed, after 30
  minutes; as a warning for money not sent back after 60.
- **The bank's statement is checked every morning** against the gateway's record of each credit, return and refund of a transfer,
  so money the gateway never heard of shows as a difference. The sandbox bank publishes the statement; NEFT money is not on it
  before its batch has run.
- **Wording:** a refund that waits is described as waiting for the payment network, not the card network.
- **Known limits:** the sandbox bank forgets when the API restarts, so earlier transfers then show as missing from its statement;
  no real bank is reached.

## 2026-12-22 — M5, third part: bank transfer on the checkout page

- **Customers can pay by bank transfer.** The checkout shows the account made for the payment (beneficiary, account number, IFSC and
  bank), the exact amount, the time it must arrive by and the networks that may be used, with copy buttons, and updates by itself when
  the money arrives. While a transfer waits, another way to pay can be chosen, but not a second transfer. A transfer that ran out of
  time says the money was not received in time and goes back if it arrives late, never that nothing was charged.
- **Money that pays nothing is said on the page**, with whether it has been sent back and the bank's return reference.
- **The sandbox's customer bank:** two buttons on the page send the exact amount or a wrong one, and
  `POST /v1/sandbox/orders/{id}/bank-transfer` sends a transfer for an order (optional `amount` and `network`) and says whether it paid,
  was sent back or is still on its way.
- **Refunds of a transfer** go back over the transfer network, by the merchant once it has been paid and by a reviewer while it is held
  for risk; a transfer cannot be disputed.
- **For the page,** the processor can say what arrived for an order and was held or returned, and whether a transfer's money is being
  applied, and it can read the bank at once. Migration 033 indexes the held money by order.
- **Known limits:** NEFT pays in half-hour batches, so it can arrive after the 15-minute order window and be sent back; the page shows
  only the latest money that paid nothing; the sandbox bank forgets its accounts when the API restarts; no real bank is reached.

## 2026-12-22 — M5, second part, second half, second step: the processor takes bank transfers

- **The processor can start a bank transfer.** It asks the bank for an account made for that one payment, and the payment waits for money
  to arrive in it from the customer's own bank. A transfer has a window of its own, `Gateway:Processor:TransferWindowMinutes` (30 by
  default, 1 to 1,440), because the money is sent from another bank and takes longer than a card or UPI approval; the order's deadline
  still caps it. The instructions (account, IFSC, amount) are given only for a transfer that is still waiting for its money.
- **The sweep reads the bank before it ends anything.** It asks the bank for the credits it reports and keeps each once, and tells the bank
  which it has kept, so a credit the gateway could not keep is reported again, is logged without its values and counted as a failure, and
  never holds up the others. Each credit is then taken one step at a time, each step saved before the next: money that fits its payment
  is matched, the payment is approved and captured, and the credit is applied; money that fits nothing is held and sent back, with the
  bank's own reference and the books of both steps. A step that fails is tried again by the next sweep, and a credit sent back
  already is recorded as it was, never sent back twice.
- **A payment is judged on the bank's clock.** Money that reached the bank in time pays the order even when the sweep sees it after the
  payment's time was up, and the payment is dated, in its record, its books and the daily report, on the day the money arrived, not the
  day it was noticed. Money that arrived after the attempt ended, or after the order's deadline, is sent back as late.
- **Matched money is never left to time out.** While money is matched to a transfer, the transfer cannot be ended by the sweep or replaced
  by another way to pay (that is refused as a payment in progress), and a transfer whose capture keeps failing is retried on every sweep
  for ever, not given up after `AuthorizationLapseHours` like a card approval: the stuck-payment alert is what tells a person.
- **What a customer types cannot pay or end a transfer.** Answering one only reports where it stands.
- **The sandbox bank is registered**, so the sweep reads it, and a sweep's result and its log line say how many bank credit steps were
  taken. The checkout does not offer bank transfer yet, and nothing reaches a transfer from outside the processor.
- **Known limits:** money that reaches the bank in time but is reported after the attempt ended is still honoured, but money the bank
  reports after the order was closed is sent back; NEFT's half-hour batches rarely fit the 15-minute order window by default, so a NEFT
  transfer is usually sent back as late unless the windows are raised; the sandbox bank forgets its accounts and credits when the API
  restarts; the sweep reads every credit still undecided and has no "due by" filter yet; the bank's limits and delays are placeholders (A17).

## 2026-12-22 — M5, second part, second half, first step: the bank's side of a bank transfer

- **A bank transfer rail has its own port.** Besides taking a payment's account and refunding it like any rail, it says where the customer
  should send the money (the beneficiary, the account, the IFSC code, the bank, and which of IMPS, NEFT and RTGS can carry that amount),
  delivers the credits the bank reports (at least once, until the gateway acknowledges each), and sends a credit back whole, at most once
  however often it is asked. A rail that serves bank transfers without all this is refused at startup, as a rail that is not a sandbox
  rail already is.
- **The sandbox has a bank.** It makes a 16-digit account for each payment (the same payment always gets the same account, and no two
  share one), takes money "sent" to any account, ours or not, as a real bank does, and reports it in the feed until it is acknowledged.
  Its networks keep to placeholder limits until the partner bank gives the real ones: IMPS up to ₹5,00,000, RTGS from ₹2,00,000, NEFT
  any amount but credited only at the next half-hour batch, so a NEFT credit is not in the feed before then. Money sent back is answered
  with the bank's reference and time, once per credit.
- **A payment is found by its account**, in memory and in PostgreSQL, whole and exactly: never by a part of it, and never an attempt of
  another kind that happens to share the reference. An account is made for one bank transfer only, and a second use is refused as the
  mistake it is, not mistaken for a lost race.
- **The daily report lists money held and money sent back**, on the day the bank received it and the day the bank sent it back. Without
  these lines reconciliation would flag the books' entries for that money as missing from the report; with them the books and the report
  agree, and a held credit that was later sent back is held on its first day and returned on its second.
- **Nothing behaves differently yet.** The sandbox bank is not registered and nothing reads its feed: matching, paying, holding and
  returning money in the sweep are the next step. Payments already stored are unchanged.
- **Known limits:** the bank's limits and delays are placeholders (A17); the sandbox bank forgets its accounts and credits when the API
  restarts, like the other sandbox networks.

## 2026-12-22 — M5, second part, first half: money a bank reports is kept

- **A credit is the record of money the bank says it received.** It carries the bank's own identifier for it, the account it was sent
  to, how much, over IMPS, NEFT or RTGS, a masked sender (never a full account number) and the time by the bank's clock. The gateway
  keeps it once, however many times the bank reports it, and its history is only ever added to: it is first *received*; then it is
  either *matched* to the bank transfer waiting for it and *applied* once that payment is taken, or *held* for one of five reasons
  (the account is none of ours, the amount is not the amount asked for, the payment ended first, it was paid already, the order is
  closed) and *returned* to the sender with the bank's reference. The rules that decide which it is live in one place: money is matched
  by the account it was sent to, never by a remark, and pays only when the amount is exact, the payment still waits, it came in time and
  the order can still be paid. Nothing is guessed, and money that does not fit is not made to.
- **Money that pays nothing is in the books.** A held credit and a returned one are booked in a liability account of their own,
  `liabilities:unmatched_bank_credits`, against the clearing account at the partner, so the books always say how much of the money in
  the bank is not yet anyone's.
- **Two stores, one set of answers.** The sandbox keeps credits in memory and the PostgreSQL store keeps them in the database; the same
  tests run against both, including the order the lists come back in and that a bank identifier in another case is another credit.
- **The database holds the rules, whatever the code does** (migration 032). A payment attempt may now be a bank transfer, whose account
  (9 to 18 digits) is made for that one attempt, with no card brand or last digits, waiting for its money and for nothing else. A credit
  pays only the bank transfer whose account it was sent to, of the same order and merchant, for exactly the amount asked, while that
  payment waits, if it came before the payment timed out and before the order's deadline (to the second); one credit pays a payment; a
  bank transfer is approved only for money matched to it; money that was matched is applied and never left to time out, fail or be
  replaced, while money merely *held* for a payment keeps neither the right money from paying it nor the payment from timing out; and the
  payment's row is locked first, so what is decided about it is decided one at a time. Credits and their history are never deleted,
  truncated or rewritten, and the books of money held and returned belong to the credit.
- **Nothing behaves differently yet.** No rail issues an account and nothing reads the bank's feed: the rail, the sandbox bank, the
  matching and the sweep are the next part. Payments already stored are unchanged.
- **Known limits:** the credit store reads a whole credit's history with it, and the lists the sweep will read have no "due by" filter
  yet; a real bank's feed, and what it costs, is for the partner bank (A17).

## 2026-12-21 — M5, first part: netbanking

- **A customer can pay by netbanking.** The checkout has a third form, "Pay with netbanking": the customer picks a bank from a list and
  presses one button. The page then asks them to approve the payment at their own bank and updates by itself once they have. The
  gateway never sees a bank login: all that is kept of the payment is the bank's name. In the sandbox there are four test banks (one
  approves, one approves and then declines for insufficient funds, one never answers, one is offline), and the "bank's page" is two
  buttons, Approve and Decline, with nothing to type, labelled as a sandbox stand-in. Any other bank is refused without being repeated
  back, and the page lists exactly the banks the rail has.
- **It is a payment like any other.** The processor, the books, refunds, the settlement schedule, set-off and the alerts handle it
  unchanged: a merchant's refund of a netbanking payment goes back through the bank. Disputes stay card-only, so a netbanking payment
  is refused as `DISPUTE_NOT_SUPPORTED`.
- **A bank's decline no longer says "try another card".** The two messages that every way of paying shares (the bank declined, and not
  enough money) told a UPI customer, and now a netbanking customer, to "try another card or a different way to pay". They now say "try a
  different way to pay", and a test pins that no message a card, a UPI address or a bank can all meet names a kind of payment.
- **Risk.** A bank's name is shared by all its customers, so the rules that count one card's or address's tries and declines
  (`MaxTriesPerInstrument`, `RISK_AFTER_DECLINES`) do not apply to a bank; the cap on one payment and the merchant's daily and burst limits
  do.
- **The database.** Migration 031 allows the new method and the new kind of approval, and adds two rules: a netbanking payment has no
  card brand and no last digits (an issuing country was already refused for anything but a card), and only a netbanking payment waits for
  a bank's approval. Payments already stored are unchanged.
- **Plan.** The rest of M5 (bank transfer, with virtual accounts, matching and returns) is planned in `docs/own-gateway.md` as working
  assumptions, with its PostgreSQL storage built together with the code that uses it. The partner bank's side is flagged as A17 in the
  compliance backlog.
- **Known limits:** no real bank is reached; the four banks are a test list; a real bank page is for the partner bank (A17).

## 2026-12-21 — M4, fifth part: the console shows who owes, and a late order is reported

- **An order whose merchant has not been paid is reported.** A card or UPI order waits with its crypto bought until its merchant
  falls due on the payout schedule, and the gateway's own sweep then sends within seconds. An order still waiting
  `Gateway:Alerts:StuckPaymentAfterMinutes` (30) after that is an URGENT alert: the custody partner or the database may be down, or
  the merchant has no wallet the crypto can go to. An order that is only waiting for a due time still to come is never reported,
  however long that is: the wait is counted from the time the merchant fell due. The text names a short
  order ID, the merchant and how long ago the merchant fell due, never an amount or a customer; at most 200 orders are named, the
  longest wait first. The alert email's summary now names this kind, and the merchants that owe with nothing to take it from, in
  words. Nothing in the database changed.
- **The console lists the merchants that owe.** A new section and tile, "Merchants that owe", show every merchant that owes the
  gateway, the one that has owed longest first, as the server gives them: what it owes in each currency, since when, for how many days,
  when its next payment falls due, and whether any of its payments is waiting. A merchant with nothing waiting that has owed the days
  the alert goes by (`MerchantOwesAfterDays`) or more is outlined with a warning badge, counted on the gateway's clock; the status
  response carries the setting for it as `alerts.merchantOwesAfterDays`. A reviewer cannot yet record a repayment or write a debt off.
- **The console says whether the merchants' books add up.** A new "Merchants' books" tile beside the ledger's says `Add up` when every
  entry on a merchant's account belongs to one merchant's payment, and otherwise `Do not add up` and how many entries belong to no
  merchant.
- **Fixed: the console's reconciliation line.** With no differences it named "the latest clean run", which was the run made last: a
  day checked again after a newer one was named instead of the newest. It now names the newest day checked clean.
- **Known limits:** an order whose crypto has not been bought yet (paid for, but the sweep cannot buy it) has no alert of its own; the
  check reads every order waiting to be paid out on each pass, which wants a "due by" filter at volume, as the sweep does; a reviewer
  cannot record a repayment or write a debt off (the accountant's, D8).

## 2026-12-20 — M4, fourth part: what a merchant owes is taken out of its settlements

- **Disputes count toward the refund limit.** The most a merchant may owe the gateway at a time (`Gateway:Refunds:MaxOwedByMerchant`,
  ₹50,000) is judged on what the books say the merchant owes, plus refunds still waiting for the network: a card dispute counts from
  the moment the network takes the money until the merchant wins it, and a dispute lost keeps counting. The refusal says what it
  counts; its code, `MERCHANT_REFUND_LIMIT`, is the same. Nothing was changed in the database for this.
- **What a merchant owes is taken out of its next settlement.** When a card or UPI order, or a payment made in a stablecoin, falls
  due to be paid out, the gateway decides once, under the lock on the merchant's refunds and disputes, how much of the settlement
  goes to the debt in the currency the customer paid: the debt at the payment's market rate, rounded down, when the settlement
  covers it, otherwise the whole settlement, repaying what it is worth rounded up and never more than was owed. The decision is
  saved on the order or the payment (`set_off`) before anything is sent, also when it takes nothing, so a send repeated after a
  failure sends the same amount. The merchant is sent the rest; a settlement taken whole leaves nothing to send, and the order or
  payment completes at once (`SETTLED_BY_SET_OFF`).
- **The books and what the merchant sees.** `SETTLEMENT_SET_OFF` takes the crypto out of what is payable to the merchant and the
  debt out of what it owes, each through the gateway's own clearing account (`assets:merchant_set_off_clearing`) in its own asset;
  `CRYPTO_SENT` then pays out only the rest, and a settlement taken whole gets `SETTLEMENT_CLOSED`, which keeps the network fee the
  quote charged. A payment's transfer is still recorded for what was really sent, so the custody partner's report still matches.
  An order or a payment shows what was taken as `setOff` (`owedCurrency`, `owedRepaid`, `taken`, `amountSent`), and the statement
  gains two types, `SettlementSetOff` and `OwedRepaid`.
- **A merchant that owes and has nothing to take it from is flagged.** `GET /v1/review/merchants/owing` (reviewers only) lists the
  merchants that owe, the one that has owed longest first: what each owes in each currency and since when (a debt begins when the
  merchant's balance goes above nothing; repaying part of it or owing more on top does not begin a new one), when its next payment
  falls due, and `nothingWaiting`. An email alert warns when a merchant has owed for `Gateway:Alerts:MerchantOwesAfterDays` days
  (7, from 1 to 365) and none of its payments is waiting to be paid out, so no settlement will take it; it names the merchant and
  the days, never an amount. A reviewer cannot record a repayment or write a debt off yet.
- **Database:** two migrations, `029_order_settlement_set_off` and `030_crypto_payment_settlement_set_off`: a `set_off` column on
  orders and on payments in crypto, and guards that hold whatever the code does (`OR009` to `OR012`): a set-off is written once,
  only while the payment waits to be sent, in its own two assets and never taking more than the merchant would be sent; a send
  needs the decision first and is for exactly what is left; a close with nothing sent needs all of it taken and the merchant to
  have fallen due. A payment in a stablecoin can now move from ready-to-settle straight to completed. The database tests prove each
  guard by its code and its words.
- **Known limits:** a payment paid out in rupees (M9) is not set off; a debt in a currency the payment was not made in is left for a
  payment that is; a settlement taken whole keeps the quoted network fee though nothing was sent (the accountant's, D8); the list of
  merchants that owe reads each owing merchant's whole history, which wants a stored balance at volume; the console does not show
  the list yet (M4's console part). Whether and when the gateway may take a merchant's money, and how long it may wait, are for the
  lawyer (A4, A16); how a set-off, a lost dispute and a debt never repaid are booked and taxed is for the accountant (D8).

## 2026-12-18 — M4, third part: a merchant is paid on a payout schedule

- **How soon a merchant is paid is now a setting.** The gateway has a default (`Gateway:Settlement:Schedule`) and a merchant can
  have its own (`Gateway:ApiKeys:Clients:N:SettlementSchedule`), each part optional and each replacing only itself, the way a
  merchant's fee terms do. `Mode` is `Immediate` (the default, and how the gateway has always paid) or `Daily`; with `Daily`, a
  `CutOff` (a time of day in UTC written `HH:mm`, `00:00` by default) and `DelayDays` (0 to 30, 0 by default). A payment bought up
  to the day's cut-off falls due at that cut-off plus the delay; one bought after it, a day later. Days are calendar days: there is
  no bank-holiday calendar yet, and India time is UTC+5:30, so a cut-off of `12:30` is 18:00 in India. A wrong value stops the
  gateway starting, and the message names the setting (and the merchant).
- **A merchant reads its schedule.** `GET /v1/settlement/schedule` gives its `mode`, `cutOffUtc` and `delayDays` (both null for
  `Immediate`) and `customTerms`, whether any of it is the merchant's own. A merchant cannot change it: it is a commercial setting
  the operator agrees with the merchant, as its fee terms are (M6 moves both into the product).
- **A card or UPI payment waits for its day.** When the gateway buys the stablecoins the payment is worth, it works out when the
  merchant falls due and writes it on the order as `settlementDueAt`. The order stays in `CryptoPurchased`, the status the merchant
  already sees between the purchase and the send, and the worker sends the crypto on its first run at or after that time. The time
  is fixed once, so a change to a merchant's schedule moves only payments bought after it. The order is refused an early send
  (`SETTLEMENT_NOT_DUE`) in the domain, and the database refuses it too (migration 027).
- **A payment in a stablecoin waits for its day too.** On the gateway's first look at a payment that is ready to be paid out (the
  crypto is in custody and the screening has approved it) the time is fixed and what is held for the merchant is booked: a new
  entry, `CRYPTO_SETTLEMENT_DUE`, releases the customer's funds into the service fee, the GST and what is payable to the merchant.
  `CRYPTO_SENT`, when the merchant is paid, clears what is payable and records the network fee and the transfer. Until then the
  merchant's balance shows the money as waiting to settle, and its statement shows `SettlementDue` and `SettlementSent`: the limit
  noted for the second part, that such a payment showed no settlement rows, is gone. A payment that was already past this step
  keeps its single `CRYPTO_SENT` entry. A payment paid out in rupees (M9) is sold and paid at once, as before. The database holds
  the same rules (migration 028).
- **A payment that waits is not a payment that is stuck.** The alert for a payout that has not gone out counts from the later of the
  approval and the day the merchant falls due, and says so ("the merchant fell due to be paid N minutes ago"). A card or UPI order
  that is late has no alert yet (M4's console and alerts part).
- **The balance says when the next payout is.** `GET /v1/balance` gains `nextSettlementAt`: the earliest time any card or UPI order
  or stablecoin payment of the merchant falls due, or null when none waits. A time already past means it is due and being sent.
  Responses for orders and for payments in crypto gain `settlementDueAt` (null for one that is paid at once, or was before this
  change).
- **Database:** two migrations, `027_order_settlement_due` and `028_crypto_payment_settlement_due`: a nullable column on each,
  an index of what is waiting, and guards that hold whatever the code does (the time is set only at the right step and never
  changes, it is not before the purchase or approval, and nothing is sent before it). Each guard has its own error code (OR003 to
  OR008), and the database tests prove each by its code and its words.
- **Known limits:** the sweep reads every waiting payment on every run (it wants a "due by" filter at volume); the cut-off is in
  UTC with no holiday calendar; a payment paid out in rupees is not scheduled; a card or UPI order that waits cannot yet be
  refunded or disputed (a refund and a dispute both need a completed order); `nextSettlementAt` is read apart from the books, so
  the two can disagree for a moment around a payout; and a statement still reads all of a merchant's entries.
- **For your lawyer:** how long the gateway may hold a merchant's money and under what terms the merchant agrees to a schedule
  (compliance backlog A4); what happens to a refund or a dispute of a payment still waiting to be paid out (A16). **For your
  accountant:** how held amounts are shown in the books while a payment waits (D8).
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-18 — M4, second part: a merchant reads its balance and a statement

- **A merchant can read what the gateway holds for it and what it owes.** `GET /v1/balance` answers with `waitingToSettle` (what
  the gateway owes the merchant and has not sent yet) and `owedToGateway` (refunds the gateway paid customers after the merchant
  had been paid, and disputed payments the card network took back, less what the merchant won back): one amount for every asset
  that is not zero. `GET /v1/statement?from=&to=&skip=&limit=` gives the books over a period of days in India time (the last 30
  by default, 366 at most; `INVALID_PERIOD` and `INVALID_DAY` otherwise): the balances at the start and the end, the totals by
  type and asset, and a page of the movements, oldest first (100 by default, 1 to 500, with `hasMore`). The opening balance plus
  the movements is always the closing balance, and the totals cover every page.
- **Nine kinds of movement:** `SettlementDue`, `SettlementSent`, `ServiceFee`, `Gst`, `NetworkFee`, `Refund`, `Chargeback`,
  `ChargebackReversed` and `Other`. A line none of the first eight explains is shown as `Other` rather than left out, so the
  balances always add up to the books. Each movement names the order or payment it belongs to and the ledger entry it comes from.
- **Nothing new is stored.** The figures are read from the ledger's entries when asked for. An entry belongs to a payment and a
  payment to a merchant, so a merchant's lines are the lines of its payments' entries on five accounts (payable, receivable,
  service fees, GST and network fee); the gateway's spread and exchange gain or loss are not shown. The ledger and the database
  did not change (no migration).
- **A check that the merchants add up.** `GET /v1/review/ledger/balances` also says whether every entry that touches one of those
  accounts belongs to a merchant (`merchantsAddUp`) and lists the ones that do not (`unattributedEntries`). Its other fields are
  as before. The console shows it with the rest of M4's console work.
- **The ledger's account codes are written once** (`AccountCodes`) instead of in each posting; the texts are the same, and a test
  pins them, because renaming one would split a merchant's history in two.
- **Known limits:** a payment in crypto settled in stablecoins (M8) shows its fee, GST and network fee but no settlement rows,
  because it is sent in one step with no amount owed in between (the payout schedule changes that); the fee the gateway keeps
  from a customer's refund of a payment in crypto is shown as `Other`; nothing takes what a merchant owes out of its settlements
  yet; and a statement reads all of a merchant's entries, which wants a stored balance before a merchant has many thousands of
  payments.
- **For your lawyer:** what "waiting to settle" and "owed" mean in the merchant agreement, and when the gateway may hold or set
  off a merchant's money (compliance backlog A4). **For your accountant:** how chargebacks and their reversals are shown in the
  books (D8).
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-16 — M4, first part: a merchant can have its own fee terms

- **A merchant can be given its own fee terms.** Until now every merchant was quoted with the gateway's rules (a 1.5% service
  fee and 18% GST on it). A merchant's settings can now carry `Fees` (`Gateway:ApiKeys:Clients:N:Fees:ServiceFeeBasisPoints`,
  `FixedFee` and `MinimumFee`). Each one replaces only its own part of the gateway's rules, a merchant with none is quoted
  exactly as before, and `0` is a real choice. They sit with the merchant's other settings until M6 lets a merchant be set up in
  the product; a merchant reads its terms and cannot change them.
- **How the fee is worked out:** the percentage of the payment, rounded up to the smallest unit, plus the fixed fee, and never
  less than the minimum fee. GST is charged at the gateway's rate on the whole fee, on top of it, and the figures still add up
  (paid = fee + GST + converted). The fixed and the minimum fee are in rupees: they apply to every payment priced in rupees (card
  and UPI orders, and payments in crypto priced in rupees, where they are converted into the stablecoin at the quote's market rate
  and rounded up); a payment priced in another currency pays the percentage only. At 1.00% plus ₹2.00, ₹10,000 pays a fee of
  ₹102.00 and ₹18.36 of GST.
- **The gateway's own rules** can carry a fixed and a minimum fee too (`Gateway:Pricing:FixedServiceFee` and
  `MinimumServiceFee`, both 0, so nothing changes until they are set).
- **`GET /v1/pricing`** shows a merchant the terms its next quote will use, and whether they are its own.
- **Checked when the API starts:** a figure out of range stops it, and the message names the merchant and the setting.
- **Traceable:** a quote made on a merchant's own terms has the merchant's name on its pricing version (`sandbox-2/acme`), so a
  payment can always be traced to the rules that priced it. The database needed no change.
- **Known limits:** terms are set in the settings, not by the merchant (M6); they apply when a quote is made, and a quote already
  made keeps the figures it had; one fixed fee and one minimum fee in rupees, not one per currency.
- **For your lawyer:** the fees a merchant pays belong in its agreement. **For your accountant:** GST on the whole fee, a fixed
  fee included (compliance backlog D2).
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-16 — M3, third part: a merchant answers a dispute, the card network rules, and a person is alerted

- **A merchant answers a dispute or accepts it,** before the card network's deadline: `POST /v1/disputes/{id}/evidence` with
  its answer as `text` (plain text, at most 5,000 characters, never a card number), or `POST /v1/disputes/{id}/accept`. An
  answer is final, and the same one sent again changes nothing. The dispute moves to `UnderReview` after an answer, and is
  `Lost` at once after an acceptance.
- **The card network rules** for the merchant (`Won`, only on a dispute the merchant answered) or against it (`Lost`). In the
  sandbox, `POST /v1/sandbox/disputes/{id}/decide` has the simulated network rule. A dispute nobody answers is lost when its
  deadline passes, and the gateway closes it by itself within seconds. The worker's three sweeps (payments, merchants' refunds,
  disputes) now each stand alone, so a refund the network keeps refusing can no longer keep a dispute from being closed on time.
- **In the books and the report:** a win gives the amount back to the processor and the merchant no longer owes it
  (`CHARGEBACK_REVERSED`), and is a line on the processor's daily report on the day the network ruled; a loss books nothing
  more. Every step is sent to the merchant as `dispute.status_changed`, now with its `cause`; the answer is never in one.
- **In the reviewer console:** a "Card disputes" section (the ones going, nearest deadline first; the last 50 that ended; the
  merchant's answer, history and notifications on request) and a "Refunds waiting for the card network" section, each with a
  tile at the top. Reviewers only watch. Reviewer API: `GET /v1/review/disputes`, `/ended`, `/{id}`, `/{id}/webhooks`, and
  `GET /v1/review/refunds/pending`.
- **Alerts:** a warning when a dispute the merchant has not answered has 48 hours or less left
  (`Gateway:Alerts:DisputeDeadlineWarnHours`, 1 to 168); URGENT when one is still open 30 minutes after its deadline (the gateway
  closes it within seconds, so its worker is not running); and a warning when a refund has waited 60 minutes for the card
  network (`Gateway:Alerts:RefundPendingAfterMinutes`, 10 to 1440). The console marks the same disputes and refunds with the same
  two settings, which the system status now shows.
- **Migration 026** makes the database hold the same rules: a dispute's step is allowed only for its cause, an answer or an
  acceptance only before the deadline, the answer is kept once and never changed, and a dispute that has ended never changes.
- **Known limits:** the simulated card network forgets its cases when the API restarts (it cannot rule on a dispute after one,
  and says so); evidence is one text answer; what merchants owe for disputes is not yet counted against the ₹50,000 refund limit
  or taken out of settlements (M4); and staff cannot answer for a merchant.
- **For your lawyer:** the deadline and the rules for answering (7 days is a placeholder), whether staff may answer for a
  merchant, what happens to a refund that was waiting when its payment was disputed, and a dispute of an order not yet
  completed (compliance backlog A16). **For your accountant:** how a won dispute's reversal and a lost dispute are shown, the
  fee and its GST on a lost dispute, and writing off what a merchant never pays (D8).
- **Checked by breaking it on purpose:** the numbers are in the commit messages.

## 2026-12-10 — A time is the same however it is read

- **The gateway takes its times to the whole microsecond,** the precision PostgreSQL keeps. Before, a time in the answer to a
  request, in its webhook or in an answer replayed for a repeated `Idempotency-Key` could carry a seventh decimal place
  (tenths of a microsecond) that the same time read back later did not have, so a merchant comparing them saw two values for
  one moment. Times read back are unchanged, and the in-memory storage now keeps the same times as PostgreSQL.
- **Tests:** the clock and the one the API registers for itself, and a card payment and its dispute recorded on PostgreSQL
  whose times are read back and notified unchanged.
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-08 — M3, second part: card disputes arrive

- **When a customer's bank disputes a card payment**, the card network takes the disputed amount back at once and tells the
  gateway, which records the dispute as `Open` with the network's case reference, the reason and its deadline for the
  merchant's answer (7 days in the sandbox). The merchant sees its disputes through the API (`GET /v1/disputes`,
  `GET /v1/disputes/{id}`, `GET /v1/orders/{id}/disputes`) and is told by webhook (`dispute.status_changed`).
- **In the sandbox,** `POST /v1/sandbox/orders/{id}/dispute` has the simulated card network dispute an order's card payment, for
  all the customer has not had back or a given amount, with a given reason.
- **The rules:** only a card payment the processor took and kept, of an order the merchant was paid for, in its currency, for
  no more than was taken, and once per payment. A disputed payment is never also refunded (`PAYMENT_DISPUTED`). Migration 025
  makes the database hold the same rules, also when a dispute and a refund or a full give-back of one payment arrive at
  once.
- **In the books and the report:** the amount is booked at once as owed by the merchant (`CHARGEBACK`) and is a line on the
  processor's daily report on the day the network opened the dispute, so the daily reconciliation matches it.
- **Known limits:** the simulated card network forgets payments when the API restarts, so a payment taken before a restart
  cannot be disputed in the sandbox (refused with `DISPUTE_NOT_SUPPORTED` and a message saying why). A dispute of an order
  paid but not yet completed is refused for now; what to do then is for 3c and your lawyer.
- **For your lawyer:** the dispute rules, deadlines and liability (compliance backlog A16). **For your accountant:** how to
  show chargebacks, and the fee and its GST when a dispute is lost (D8).
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-07 — M3, first part: merchants refund payments they have been paid for

- **A merchant can refund** all or part of a card or UPI payment once it has been paid for the order
  (`POST /v1/orders/{id}/refunds` with an amount and a reason; `GET` lists an order's refunds). The money goes back over the
  network it came by. A payment can be refunded in several parts, never more in all than was taken, and only within 180 days
  of being taken (`Gateway:Refunds:WindowDays`).
- **The gateway pays the customer at once and the merchant owes it the amount**, up to ₹50,000 owed per merchant
  (`Gateway:Refunds:MaxOwedByMerchant`). Taking it out of later settlements comes with M4; until then the limit counts every
  refund the merchant has made.
- **Never paid twice:** a refund the network has not confirmed stays `Pending` and is sent again by the background sweep
  under its own identifier. Migration 024 makes the database refuse refunds that come to more than was taken, a refund of a
  payment the merchant was not paid for, any change to a refund's history, and a full refund by the gateway of a payment the
  merchant has refunded part of.
- **In the books, the report and the webhooks:** each refund that went through is booked as money the merchant owes
  (`FIAT_REFUNDED`), is a line on the processor's daily report at the time the network returned the money, and each step is
  sent to the merchant as `refund.status_changed`.
- **For your lawyer:** whether the gateway may pay a refund before the merchant pays it back (compliance backlog A14), and the
  refund window and timelines (A15). **For your accountant:** how to account for what merchants owe (D7), and whether the
  gateway keeps its fee and the GST on it when a merchant refunds (D3). The M3 plan assumes it keeps them, with no credit note;
  the 2026-11-28 decisions assumed the opposite. This needs your decision.
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M2, fourth slice: refund a payment held only for risk

- **A reviewer can refund** a card or UPI payment held by the risk rules alone straight from review, with a reason
  (`POST /v1/review/orders/{id}/refund`, or "Refund the customer" in the console). The money goes back over the network it came
  by; the merchant is not settled; the customer's page shows the refund.
- **Not for compliance holds:** a payment the screening held, even beside a risk reason, is refused (`REFUND_NOT_ALLOWED`) and
  keeps the reject, freeze-and-report, release path. Migration 023 makes the database refuse it too.
- **For your lawyer:** whether refunding a suspected-fraud payment without a report is always allowed (compliance backlog A13).
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M2, third slice: risky payments wait for a reviewer after they are taken

- **A large payment** (from ₹20,000, or ₹75,000 for a verified merchant: `HoldPaymentsFromAmount`,
  `VerifiedHoldPaymentsFromAmount`) **or one taken after several declines** on its card or UPI address (2 in the hour before,
  with any merchant: `HoldAfterDeclines`) now waits for a reviewer before the merchant is settled. The money is taken and
  booked; nothing is bought for the merchant until a reviewer approves.
- **The reviewer sees why** (`RISK_LARGE_PAYMENT`, `RISK_AFTER_DECLINES`), beside any reason the compliance screening gave;
  the merchant sees only that the payment is on hold. A customer refusing their own UPI request is not a decline.
- **Only the processor's payments** are held by these rules.
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M2, second slice: cards issued abroad are declined

- **A rule on the card's country:** a card is taken only if the bank that issued it is in one of the allowed countries
  (`Gateway:Risk:AllowedCardIssuerCountries`, India to start). A card whose country is not known is declined; UPI is not
  checked. Like the other risk rules it runs before the payment network is asked, so the customer is told nothing was charged,
  in words that name no country, and is offered UPI.
- **The issuing country is kept with each attempt** (migration 022), so a person can see where a card came from. It never
  changes once stored.
- **Two sandbox test cards issued abroad:** `4000 0082 6000 0000` (United Kingdom) and `4000 0084 0000 0001` (United States).
- **For your lawyer:** whether taking cards issued abroad needs a cross-border authorisation (compliance backlog A12).
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M9, sixth slice (part d): the exchange and the payout network are reconciled with the books

- **Two more daily reports:** the exchange's (each sale, with what it paid in rupees) and the payout network's (each payout that
  went through, at the network's own time). A payout still on its way, or one that failed or came back, is in neither.
- **Differences:** a sale the books do not have, or a payout the network made that the gateway has not yet seen go through,
  shows as `MISSING_IN_LEDGER`; the second clears once the gateway catches up.
- **Not yet:** the payout network's charges to the gateway are not reconciled.
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M9, sixth slice (part c): alerts for payouts of rupees

- **A payout waiting for a person** is reported at once as a warning, and as urgent once past the 24-hour review limit, saying
  why it waits and whether the merchant has another account in use.
- **A payout the gateway cannot send** (a sold payment not paid out, or a failed payout not sent again when due) is urgent after
  30 minutes. Such a payout used up no attempt, so before this it would never have reached a person.
- **A payout the network never confirms** is a warning after 2 hours (`Gateway:Alerts:RupeePayoutUnconfirmedAfterMinutes`, 10 to
  1440); for example one the simulated network forgot when the gateway restarted.
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M9, sixth slice (part b): the console shows payouts waiting for a person

- **A "Payouts waiting" tile and section** in the reviewer console: why each payout waits, how often it was sent, the payment's
  account and the merchant's account in use now (masked), and only the decisions that can be taken ("Send again", "Send to the
  account in use"), each with a reason.
- **A payment's record shows the sale and every payout sent**, with the partners' references and what the network charged.
- **Checked in a real browser** against the real API on a real database, desktop and phone (dark), including a payout sent to a
  new bank account and confirmed by the background worker.

## 2026-12-02 — M9, sixth slice (part a): a person sends a stuck payout again, or to the merchant's account in use

- **A list of payouts waiting for a person** (`GET /v1/review/crypto-payments/payouts`): a sold payment whose account was
  withdrawn, and a failed payout the gateway will not send again by itself (sent back by the bank, a limit, or no attempts left).
- **Two decisions, each with a reason:** send the payout again to the same account (`/retry-payout`), or to the merchant's account
  of the same kind in use now (`/redirect-payout`), never to one still in its cooling-off period.
- **Nothing is recorded unless the payout was sent:** if the payout network cannot be reached, the answer is `503` and nothing
  changes; a refused decision sends nothing; two reviewers at once send it once.
- **Migration 021:** the two decisions are review actions; a payment's destination can change only by a redirect, from a sold
  payment or a failed payout, to an approved destination of the same merchant and kind.
- **Reviewers see the sale and every payout** in a payment's full view, with the partners and what the network charged.
- **Not yet:** the console (6b), alerts (6c) and reconciliation (6d) for payouts in rupees.
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M9, fifth slice: merchants ask to be paid in rupees through the API

- **`POST /v1/crypto-payments` takes `"settleIn": "INR"`.** The answer shows the rupee split (spread, fee, GST, payout charge and
  the merchant's share, in rupees), the payout network and the payout destination. Payments in the stablecoin answer as before.
- **The payment shows its payout:** the network, the amount, the masked destination, the network's reference (a UTR), the attempts
  and when it was sent and confirmed. Never the account number, the holder's name, the gateway's partners or the sale.
- **Webhooks and the customer's page** needed no change; tests show the new statuses reach the merchant and that the customer
  sees only "payment received".
- **Reviewers** see held rupee payments in the queue and in full; approving one sells and pays out at once.
- **Checked with the real API on a real database**, including a restart while a payout was in flight.
- **For you to decide:** whether a merchant's view of a payment's ledger should leave out the gateway's spread and its gain or loss
  on the sale.
- **Checked by breaking it on purpose:** the numbers are in the commit message.

## 2026-12-02 — M9, fourth slice: payments paid out in rupees are stored in PostgreSQL

- **Migration 020.** A payment's settlement can be in the stablecoin or in rupees, each with its own figures that the database
  checks: in rupees, the spread, the fee, the GST, the payout charge and the merchant's share add up to the price, which is in
  rupees, with no wallet and no network fee.
- **A payment can only name its own merchant's bank account or UPI address**, enforced by the database.
- **The quote cannot change once stored**, and a recorded sale cannot change: every part was tried on its own.
- **Every payout sent is kept**, failed ones included, with the network's own reference and times; only the latest can be
  confirmed, once, and a payment is paid out at most once. Payouts cannot be edited or deleted.
- **The store** writes and reads the rupee figures, the destination, the sale and the payouts, refuses a payment whose payouts
  disagree with its history, and its sweep includes the new steps. A payment now keeps all its payouts in order, not only the
  latest.
- **Not yet:** the merchant API, webhooks and page (slice 5), the console, alerts and reconciliation (slice 6).
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-02 — M9, third slice (part b): a payment paid out in rupees, from start to end

- **A payment can ask for the merchant to be paid in rupees** (`SettleIn = "INR"` on the service; the API comes with slice 5). The
  quote only offers the networks that reach a bank account or UPI address the merchant has in use, and the payment is created for
  that destination. No settlement wallet is needed, and no network fee is recovered.
- **The customer is screened before paying** as for any payment in crypto; there is no merchant wallet to screen, and the decision
  says so.
- **Once approved, the stablecoin is sold and the rupees are paid out** over the chosen network, then followed until the network
  confirms them. The books show the sale and the payout, with the network's own time and what it actually charged.
- **Retries:** a payout that failed because the network was down, or without an explanation, is sent again after 15 minutes, up to 5
  attempts. A payout the bank sent back, or one over a limit, waits for a person (compliance backlog A11, for the lawyer).
- **An account withdrawn after the payment was made is never paid into**; the payment waits for a person. A replaced account is
  still the merchant's own, so a payment on its way is completed there.
- **Not yet:** storage in PostgreSQL, the merchant API and webhooks, the console, alerts and reconciliation for these payments.
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-02 — M9, third slice (part a): a simulated exchange and payout network

- **Two new ports** the payment flow will use: an exchange that sells the customer's stablecoin for rupees, and a payout
  network that sends rupees to a beneficiary the payout partner holds (by its reference, never account details) and later says
  whether the payout went through. Both can be asked again safely: one sale per payment, one payout per payment and attempt.
- **Simulated exchange:** pays the sandbox market rate less 0.1%, so a sale is a little short of what the quote assumed; the
  books will show the difference as a loss on the exchange.
- **Simulated payout network:** UPI takes no time, IMPS a minute, RTGS five and NEFT half an hour (by the gateway's clock), each
  with the charge the default settings assume. It pays only accounts the simulated partner has checked, over a network that fits
  them. Two more test accounts of each kind fail on purpose: one whose bank returns every payout, and one whose first payout
  times out and whose retry goes through.
- **Settings** `Gateway:RupeeSettlement` (spread, networks with their limits and charges, retry time, attempts), checked when the
  API starts. The limits and charges are placeholders, not any bank's rules.
- **Not yet:** the steps that sell and send (next part), storage, the merchant API, the console.
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-02 — M9, second slice (part c): payout accounts in the reviewer's console, and an alert

- **Reviewer API:** the payout accounts waiting for review (`GET /v1/review/payout-destinations`), one in any state, the
  merchant notifications about it, and approve, reject and withdraw, each with a reason. A reviewer sees the merchant's own name
  beside the name the bank holds on the account, how they compare, the partner's screening and the history, never an account
  number. A holder on a sanctions list cannot be approved.
- **Console:** a "Payout accounts to review" tile and section, built like the one for wallets: the two names side by side,
  badges for the comparison and the screening, Approve and Reject (a sanctioned holder can only be rejected). The failed
  notifications list now says whether each is about an order, a payment, a wallet or a payout account (a payment in crypto
  used to be labelled a wallet). Checked in a real browser, including a phone in dark mode.
- **Alert:** a payout account waiting for review longer than the review warning time (18 hours) is reported, like a new wallet,
  with the kind, the merchant and the hours only.
- **Slice 2 is complete in the sandbox.** A merchant is not paid in rupees yet: the exchange, the payout network and the steps
  that use them are the next slice.
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-02 — M9, second slice (part b): payout destinations are stored, and merchants register them by API

- **Stored in PostgreSQL** (migration 019), with the guarantees settlement wallets have: history that cannot be changed, a
  closed destination stays closed, an approved one can only be disabled, a blocked holder can never be approved, a decision
  always has a reason, and a change and its notification are saved together. The database refuses a masked form with more than
  four digits in a row, so an account number cannot end up in it by mistake; a test searches the tables and the queued webhooks
  for the account number and finds it nowhere.
- **Merchant API:** `GET` and `POST /v1/payout-destinations` (a bank account with `accountNumber` and `ifsc`, or a UPI address)
  and `POST /v1/payout-destinations/{id}/disable`. What comes back is the masked form and a neutral status
  (`UnderReview`, `CoolingOff`, `Active`, `Replaced`, `NotAccepted`, `Disabled`), never the name on the account or anything about
  the check. A request that mixes the fields of the two kinds is refused.
- **When the payout partner cannot be reached,** nothing is registered and the answer is `503` with `Retry-After: 30`, so a
  client retries instead of treating it as a mistake in its request.
- **Webhook** `payout_destination.status_changed`, signed like the others, with the masked form only.
- **Not yet:** the reviewer's API, console and alerts for destinations (part c).
- **Checked on the real database and by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-01 — M9, second slice (part a): where a merchant is paid in rupees

- **A merchant's bank account or UPI address** can now be registered (rules and service, in memory; the API comes next). It is
  checked with the payout partner, which confirms the account exists and is open and says whose it is. The gateway keeps the
  partner's reference and a masked form such as `Test Bank XXXX0001`, never the account number.
- **Whose account it is.** The name on the account is compared with the merchant's name. An account in the merchant's own
  name, with a clean screening, is approved at once; a similar or different name, or a risky holder, waits for a reviewer; a
  holder on a sanctions list can never be approved; a closed account, or a partner that does not answer, means nothing is
  registered.
- **Cooling-off, like settlement wallets:** 24 hours before a destination can be paid into (a setting, 0 to 720 hours), one
  destination in use for each kind (a bank account, a UPI address), a replacement takes over when it becomes usable, and only one
  change of each kind can wait. The merchant is told of every change by webhook, in its own terms only.
- **Test accounts only in the sandbox:** the simulated partner accepts the published test accounts and refuses anything else,
  even a real account number. They are listed in `docs/own-gateway.md`.
- **Not yet:** storage in PostgreSQL, the merchant API, the reviewer's console and alerts for destinations (parts b and c).
  New questions for your lawyer and accountant: A10 (whose account a merchant may be paid into) and C11 (bank details as
  personal data) in `docs/compliance-backlog.md`.
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-01 — M9, first slice: a merchant can be paid in rupees (the domain)

- **The quote.** A quote can now say the merchant is paid in rupees, not in the stablecoin the customer sent. The merchant's
  share is fixed from the price: the spread (0.5%, its own setting), the service fee, the GST on the fee and the charge of the
  payout network are taken from it, each rounded up, and the five figures add up to the price to the last paisa. The payout
  network is the first, in the order set, whose limits hold what the merchant would be left with after that network's own
  charge. A quote is refused, with a reason, when the price is in another currency, when nothing would be left, or when no
  network can take the amount.
- **The payment.** The same payment now goes `ReadyToSettle` → `Sold` → `PayoutInitiated` → `Completed` when the merchant is
  paid in rupees, with a failed payout (`PayoutFailed`) tried again. The sale must be of everything the customer paid; the
  payout must be exactly what the merchant is owed, over the network the quote chose; a confirmation must be for the payout
  that was sent. A payment can be given up on after the sale or after a failed payout, never while a payout is unconfirmed.
  A rupee payment has a payout destination and no wallet; a stablecoin payment has a wallet and no destination.
- **The books.** Two new entries: the stablecoin **sold** (the merchant's share becomes payable; the fee, the GST, the spread
  and the payout charge are the gateway's; what the exchange paid above or below the price is a gain or a loss on the
  exchange) and the rupees **paid out** (the network's charge is an expense). After both, nothing is owed or held.
- **The customer** sees nothing new: the sale and the payout look like any received payment.
- **The database** knows the three new states and their moves (migration 018, with its own constraint tests). A payment
  settled in rupees cannot be stored yet, and cannot be created through the API: the destination, the simulated exchange and
  payout network, the storage and the API are the next slices.
- **Placeholders, not the banks' rules:** the limits and charges of UPI, IMPS, NEFT and RTGS. New questions for your lawyer and
  accountant are in `docs/compliance-backlog.md` (A9, B10, and B5 extended).
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-01 — M8, sixth slice (part d): the custody partner is reconciled too

- **A second report in the daily reconciliation.** Besides the provider that collects rupees, the custody partner's report
  for the previous day is compared with the books, by transaction hash. It covers both ways of paying: the crypto sent to
  merchants for orders paid by card or UPI, and, for payments in crypto, what reached the deposit addresses, what was paid to
  merchants and what was sent back to customers.
- **Stray crypto is found.** A transfer to a deposit address that no payment accepted (a second transfer, or another coin) now
  shows as money the provider reports that the books do not have, and the alert check reports it as urgent. So does a deposit
  that is still waiting for confirmations, until it is booked.
- **In the console,** a difference names an "order or payment".
- **Same limit as the rest of the sandbox:** the sandbox's custody report is made from what the simulated network did, so it
  forgets everything when the gateway restarts.
- **Checked on the real database too,** and by breaking it on purpose: the numbers and what was found are in the commit message.
- **M8 is complete in the sandbox.**

## 2026-12-01 — M8, sixth slice (part c): alerts for payments in crypto

- **Held too long.** A payment in crypto held for a person is reported after 18 hours and as urgent past the 24-hour limit,
  exactly like a held order.
- **Stuck.** A payment the gateway's own sweep cannot move on for 30 minutes is urgent: the customer's crypto was received but
  cannot be screened, the payment was approved but the merchant has not been paid, or a refund has not gone out. A refund
  worth no more than what the network charges to send it is a warning: nothing is sent until a person decides.
- **Not confirming.** A customer's transfer, or the payout to the merchant, that still lacks its blocks after 2 hours
  (`Gateway:Alerts:DepositUnconfirmedAfterMinutes`, from 10 to 1440) is a warning: it may have been dropped or replaced.
- **Nothing private in an alert:** a short payment ID and the merchant, never the customer, a wallet or an address. At most
  200 of a kind are named, longest waiting first. The console's "Open problems" shows them too.
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-01 — M8, sixth slice (part b): payments in crypto in the reviewer console

- **One list for everything waiting for a person.** The held and frozen lists in the compliance console now include payments
  in crypto, marked "In crypto", with the paying wallet and the screening reasons, longest-waiting first alongside orders paid
  by card or UPI. The tiles count both.
- **The same decisions.** Approve, reject, freeze and report, and release for refund work on a payment in crypto exactly as
  on an order, with the same reason form; each payment shows its own record (steps, screening, decisions) on request.
- **Checked in a real browser** (headless Chromium on the running app, with a throwaway reviewer account): the lists with three
  payments in crypto and one order, the record, an approval that paid the merchant, a rejection then a freeze with a report
  reference then a release that refunded the payer, and an order approved the way it always was; no console errors, and no
  horizontal overflow on a phone.

## 2026-12-01 — M8, sixth slice (part a): reviewers can decide on payments in crypto

- **The same queue and decisions as for orders.** `GET /v1/review/crypto-payments/queue` lists payments in crypto held for a
  person or rejected, longest-waiting first, flagged "overdue" after the 24-hour review limit, with the paying wallet and the
  screening reasons merchants never see; `/frozen` lists the frozen ones; `GET /v1/review/crypto-payments/{id}` shows one in
  full (its real status and every step, every screening decision, every review action).
- **Decisions.** `approve`, `reject`, `freeze` (with the reference of the report filed) and `release` each need a reason, are
  taken under the payment's lock, are saved with who made them and why, and move the payment on in the same call: an
  approval pays the merchant; a release sends the crypto back to the paying wallet, less the network fee. A decision that
  does not fit the payment's state, or is taken twice, is refused and leaves no trace.
- **What merchants see does not change:** a hold, then a payout or a refund, with their own numbering and no reason.
- **Checked on the real database too:** the queue is read from the stored rows by one gateway instance and the decisions are
  taken and kept through another.
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-01 — M8, fifth slice: customers pay in crypto on a hosted page

- **A page for the customer.** A payment in crypto now has a `checkoutUrl` (`/pay/<link>`), returned with every answer about the
  payment. It shows the merchant's name, the price in rupees, the exact amount to send, the network and the address (each with a
  copy button), the time left and two plain warnings; then the confirmations as they build, then the result. It updates by
  itself, works without script, and is locked down like the page for cards and UPI.
- **What a customer may know.** Waiting for the transfer, waiting for the network, payment received, expired, refund started,
  refunded. Review, rejection, freezing, settlement and failure all look like "payment received". A refund says why only when
  the customer's own transfer is the reason (the wrong amount, too late), and says what was sent back and what was kept.
- **Links are signed for their purpose.** A link to a payment never opens an order, and a link to an order never opens a
  payment; an unknown, altered or foreign link gives the same "not found" page.
- **Sandbox.** A form on the page sends from a made-up test wallet (the exact amount, the exact amount still waiting for the
  network, or too little), and a button adds the confirming blocks.
- **Checked in a real browser:** the phone and desktop layouts (light and dark), the copy buttons, the countdown, the page
  updating by itself, and the whole sandbox flow, with no console errors and no content-security-policy violations.
- **Checked by breaking it on purpose:** the numbers and what was found are in the commit message.

## 2026-12-01 — M8, fourth slice: merchants can take payments in crypto through the API

- **New endpoints.** `POST /v1/crypto-payments` creates a payment (one per `Idempotency-Key`): the merchant says the price in
  rupees, which stablecoin the customer pays in and who the customer is, and gets back the deposit address, the exact amount to
  send, the deadline and how the amount splits. `GET /v1/crypto-payments/{id}` and `.../ledger` show it, and
  `GET /v1/crypto-payments/assets` lists what a customer may pay in. Refusals have stable codes (`UNSUPPORTED_ASSET`,
  `NO_SETTLEMENT_WALLET`, `KYC_REQUIRED`, `BELOW_MINIMUM_AMOUNT`, and so on).
- **A merchant sees what it should and no more.** Review, rejection and freezing all look like `OnHold`; its events are numbered on
  their own; the paying wallet is not shown. Why a deposit was refunded (the wrong amount, too late) is shown, because it is not
  a secret.
- **Webhooks.** Every status change a merchant may see is posted to its webhook (`crypto_payment.status_changed`), signed, in
  order, and saved in the same transaction as the change, in memory and in PostgreSQL.
- **Sandbox simulations.** `POST /v1/sandbox/crypto-payments/{id}/deposit` plays the customer sending crypto (the exact amount by
  default, or another amount, or from a risky wallet) and `.../confirm` adds the blocks that confirm it. The background worker
  moves payments on without anyone asking.
- **Shared code, not copied:** the one-request-per-key logic now lives in one place used by orders and payments, with the same
  behaviour and tests.
- **Checked by breaking it on purpose:** the new code was broken in many small ways, each noticed by a test (the numbers and what
  was found are in the commit message).

## 2026-12-01 — M8, third slice: payments in crypto are kept in PostgreSQL

- **Migration 017** adds the tables for a payment in crypto: the payment with its quote, its history, its compliance decisions
  and its reviewer actions. The database enforces what the code does: the allowed moves (a test compares the table with the
  code), history that continues from the last event and can never be changed, figures that add up to what the customer sent,
  a deposit address that belongs to one payment, and a transaction that can pay only one payment.
- **One transaction for a step and its ledger entry**, a version check that refuses a stale copy, and a lock that holds across
  instances, exactly as for orders. A test runs two instances against one database and the merchant is paid once.
- **The ledger now belongs to orders and crypto payments:** an entry's foreign key to orders is replaced by a check, at commit,
  that its subject is an order or a crypto payment. An entry for neither is refused, and the payment's change with it.
- **Checked by breaking it on purpose:** 26 deliberate small bugs in the store and the stored forms, and 25 in the migration's
  constraints, were each noticed by a test, except one that cannot show (a check that two other guards already cover); the
  ones that were not at first showed gaps, and tests were added. A trigger that compared a missing previous state with `<>`,
  which would have let an event slip through, now uses `IS DISTINCT FROM`.
- **Not reachable yet:** the merchant API, the webhooks and the customer's page are the next slices.

## 2026-12-01 — M8, second slice: a payment in crypto runs from start to finish, in memory

- **The service:** a merchant's request (a rupee price, a stablecoin, a customer) becomes a payment with a deposit address
  of its own, after the customer is screened and the merchant's settlement wallet is checked. The service then watches the
  address, counts confirmations, screens the paying wallet, pays the merchant, or refunds, one step at a time under a lock
  per payment. Every step re-reads the payment, calls a provider that does nothing twice, and saves the state change with its
  ledger entry, so running it again is always safe; a sweep resumes whatever stopped, and one payment failing does not stop
  the others.
- **A simulated network, for the sandbox only:** a test sends a transfer to the deposit address and "mines" blocks, and the
  simulated custody partner reports it, sends the merchant's settlement and sends refunds. Nothing here reaches a real chain.
- **The rules, as tested:** the exact amount first seen in time is accepted; any other amount, or one seen after the deadline,
  is refunded to the paying wallet less what the network charges, unless that would leave nothing (then a person decides). A
  deposit seen in time is honoured even if the gateway noticed it late; a deposit to an expired payment is still looked for
  for 72 hours. A risky paying wallet, a screening outage or a large payment waits for a person; a blocked wallet is rejected.
- **A customer's limits now add up everything they pay**, by card or in crypto: the daily and monthly limits count both. The
  wording of a refusal before payment (which never gives away a sanctions or wallet finding) now lives in one place that both
  flows use; a rejection with no reason no longer risks a crash.
- **New settings (`Gateway__CryptoPayments__...`):** `PaymentWindowMinutes` (30), `AcceptedAssets` (the seven settlement
  stablecoins) and `LateDepositWatchHours` (72). They are checked at startup.
- **Checked by breaking it on purpose:** 72 more deliberate small bugs in the new code and its simulated network were each
  noticed by a test; the ones that were not at first showed gaps, and tests were added.
- **Not reachable yet:** the service is not wired into the running API, nothing is stored in PostgreSQL for it, and there is no
  page for a customer. Those are the next slices (`docs/own-gateway.md`, "M8").

## 2026-12-01 — M8 begins: the domain for customers who pay in stablecoins

- **The first slice of "customers pay in crypto" is the rules, with no service or storage yet.** A merchant asks for a price in
  rupees; the customer is quoted the amount of a stablecoin (USDC or USDT) at the market rate, rounded up, with the service
  fee, the GST on it and the network fee taken from that amount, so the merchant is left with a figure that always adds up.
  Limits, stale or missing prices and amounts too small to cover the fees are refused with their own reasons.
- **A payment in crypto is a state machine with every move recorded:** awaiting the deposit, confirming, received, held for
  review, ready to settle, settlement sent, completed; or expired, rejected, frozen, refund pending, refunded, failed. The first
  transfer seen decides it. Exactly the amount, seen in time, is accepted. Any other amount, or one seen after the deadline,
  goes to refund. A deposit seen in time but noticed after the payment expired is still honoured. Review actions need a
  reason and a reviewer, and freezing needs the reference of the report filed.
- **The ledger entries:** a confirmed deposit is booked as funds held for customers (never revenue); paying the merchant takes
  the fee, the GST and the network fee out of it; a refund returns it, less the fee kept. After either, nothing is left held.
- **Checked by breaking it on purpose:** 114 deliberate small bugs in the new code were each noticed by a test; the ones that
  were not at first showed gaps, and tests were added.
- **This entry is the plan's first step, not a working feature:** nothing can create a payment in crypto yet. The plan and its
  assumptions are in `docs/own-gateway.md` ("M8").

## 2026-12-01 — Fix: a payment already started now counts toward the merchant's daily limit

- **What was wrong:** the daily limit per merchant added up payments that were waiting for the customer's bank, approved or
  taken, but not a payment that had been saved and was still waiting for the network to answer. Two payments of one merchant
  that arrived while the first was waiting for that answer could both pass a limit they should have shared. With a real
  network, which takes a moment to answer, the gap would have been wide. It was found when a test that overlaps two payments
  failed on a cold start; the test had only passed because the simulated network answered too quickly to show the gap.
- **The fix:** a payment counts from the moment it is saved, in the in-memory and the PostgreSQL stores. No migration is
  needed. The overlap test now makes the network slow to answer, so it fails every time without the fix, and the store tests
  state the rule.
- **What it does not change:** the limit on tries with one card or UPI address, which is counted across merchants and is not
  locked, as before.

## 2026-12-01 — The goal restated; the plan now covers both directions

- **Your goal, in your words:** "to make a payment gateway for crypto to fiat and fiat to crypto like the visa, mastercard
  kind of things." Today one direction is built in the sandbox, fiat to crypto: a customer pays rupees and the merchant
  is settled in stablecoins. The other, crypto to fiat (a customer pays stablecoins, the merchant is paid rupees), is not
  built.
- **The plan records the road to it** (`docs/own-gateway.md`): a table of the three directions with their status, two new
  milestones, M8 (customers pay in stablecoins) and M9 (merchants settled in rupees), and a recommended order. Decision 1
  in `docs/decisions.md` and the README intro say the same. "Like Visa and Mastercard" is read as a service layer over the
  existing networks, not a new card network; a crypto-funded card is listed as a further option that needs a licensed
  issuer. Say if that reading is wrong.
- **The compliance backlog gains** the questions the new direction raises (receiving customers' stablecoins, paying
  merchants rupees, and the lawyer question on which steps need a licensed partner).
- Documents only; no code changed in this entry.

## 2026-11-28 — Milestone 2 begins: risk rules that decline a payment before the network is asked

- **Every payment is checked against limits you can change, before the customer's bank is asked.** The first rule that
  fails declines the payment: it is saved as a declined attempt with the rule's own reason (`CURRENCY_NOT_ACCEPTED`,
  `AMOUNT_ABOVE_LIMIT`, `MERCHANT_DAILY_LIMIT`, `INSTRUMENT_VELOCITY_LIMIT` or `MERCHANT_VELOCITY_LIMIT`), the network
  is never asked, and nothing is charged. A try that is refused does not end an attempt of the same order that is still
  waiting.
- **The rules, all settings under `Gateway__Risk__...` and conservative placeholders for your lawyer and accountant:** rupees
  only; at most ₹25,000 for one payment; at most ₹100,000 taken or in progress per merchant over a rolling 24 hours; at most
  5 tries with one card or UPI address in 60 minutes, counted across all merchants (slows card testing); at most 60 tries
  by one merchant's customers in 10 minutes. A merchant you list in `VerifiedMerchants` (after full business verification)
  gets ₹100,000 and ₹1,000,000. Nobody is verified by default. Settings are checked at startup: for example, a verified
  merchant's caps may not be lower than anyone else's.
- **Two payments of one merchant cannot both slip under a limit.** They are judged and saved one at a time under a
  merchant lock, taken inside the order's payment lock and let go before the network is asked. A test makes two payments
  overlap on purpose. The limit on tries with one card or address is counted across merchants and is not locked, so tries at
  the same instant can pass it by a try or two.
- **Customers see why, in words that do not give a limit away.** Because the network was never asked, those messages say
  nothing was charged; a test pins that set. Two indexes (migration 016) keep the two look-ups cheap; the query planner was
  checked to use them.
- **A side effect:** a rupee order is now capped far below the compliance amount threshold (5,000 USD), so what holds a
  payment for review today is the wallet screening and the customer limits, not its size. Tests that used a large dollar
  order to get a hold now use a high-risk wallet.
- **Not built yet in M2:** holding risky payments that are allowed through for the reviewer (a large amount, a success after
  several declines on the same card or address), and a country rule for the card's issuer.
- Checked with tests for each rule and its edge, the settings, the processor (nothing asked, nothing charged, the
  waiting attempt kept, the race), both stores and the checkout page; 39 deliberate breakages of the rules, the settings,
  the evaluator, the processor, both stores and the wording are all caught. A real run (the actual API on PostgreSQL)
  refused a ₹30,000 payment with the customer's words, let ₹25,000 through to the bank's approval, allowed three tries with
  one address and refused the fourth, took four ₹25,000 payments and refused a fifth, and the database kept every refusal
  as a declined attempt with its reason and no trace of the network having been asked.

## 2026-11-28 — GST on the fee, shown apart from it

- **GST is charged on the service fee, on top of it, and shown as its own figure.** The default is 18%
  (`Gateway__Pricing__GstBasisPoints`, 1800; 0 charges none; at most 5000). For 10,000 INR: fee 150.00, GST 27.00, and
  9,823.00 converted, where the merchant used to have 9,850.00 converted. The quote answers with `serviceFee`, `gst`
  and `netSourceAmount`, and the figures always add up (paid = fee + GST + converted). The GST is rounded up to the
  smallest unit and is not charged on the spread. Pricing policy version `sandbox-2` marks the new maths.
- **The ledger posts it apart.** The purchase entry credits `service_fees` with the fee and a new liability account,
  `gst_payable`, with the GST: the GST is owed to the tax authority, so it is neither the gateway's revenue nor customer
  money. With no GST the line is not posted.
- A small migration (015) gives each quote a `gst_amount` (none for quotes made before) and changes the database check
  to paid = fee + GST + converted; three more database checks cover it.
- These are your working assumptions on accounting treatment (GST at 18% on our fees, fee and GST as separate lines);
  the accountant still decides whether the GST goes on top of the fee or inside it, whether it applies to the spread, and
  how it is rounded (compliance backlog, item D2). Settlement reports and invoices are not built yet (merchant statements
  come with milestone M4), and a refund today happens only before the fee is taken, so credit notes wait for refunds after
  settlement (M3).
- Checked with tests for the maths (the 150 / 27 / 9,823 example, rounding in rupees and in yen, the limits, the figures
  always adding up), the ledger lines, the settings, the quote's answer and the database round trip; 16 deliberate
  breakages are all caught. A real run (the actual API on PostgreSQL) priced an order, took the test payment and read back
  the quote, the ledger lines and the stored figures: fee 150.00, GST 27.00 and 9,823.00 converted, with both customer
  money accounts at zero afterwards and 27.00 sitting in `gst_payable`.

## 2026-11-28 — Customer money has its own ledger accounts

- **Two liability accounts replace the single `customer_orders`.** `funds_held_for_customers` holds what a customer paid
  in rupees until it is converted or refunded; `payable_to_merchants` holds what a merchant is owed in the stablecoin
  until it is sent. Neither is revenue, and both are apart from the company's own money (the fee, the spread, the
  network-fee recovery, expenses and owner funding). The amounts and postings are exactly as before: only the names
  and the meaning of each account changed.
- Customer money reaches revenue only through the three named fee lines of a purchase entry. A test checks that, and
  another follows one order from paid, to converted, to sent.
- Entries already in a development database keep the old account name, so finish or discard orders in flight before
  upgrading a sandbox database. This is your working assumption on accounting treatment (customer money in transit is a
  liability, never revenue); the accountant signs off the chart of accounts (compliance backlog, item D1).

## 2026-11-28 — An email when a payment is stuck

- **The alert check now watches the payment processor.** Three situations are emailed as URGENT, and shown in the
  reviewer console's open problems: a payment the network approved but the gateway could not capture, and a payment
  that was captured but whose order has not recorded it, each after 30 minutes
  (`Gateway__Alerts__StuckPaymentAfterMinutes`, 5 to 1440); and an approval the gateway gave up on after 24 hours,
  which may have left the customer debited, so someone checks the payment network's own report (reported for 7 days,
  `Gateway__Alerts__LapsedApprovalReportDays`, 1 to 90). Before, these were only written to the log.
- The gateway's own sweep keeps trying meanwhile, so an email means the sweep cannot finish (the network or the
  database is down). The text names the order by its first eight characters and the merchant, never the customer. The
  "all clear" email now mentions stuck payments, and the console's email history counts them.
- A small migration (014) adds an index for the look-up of given-up approvals, which runs with every check; the query
  planner was checked to use it.
- Checked with a real run: the actual API on PostgreSQL, with an approved payment the network does not know, ten minutes
  old. The sweep kept failing to capture it, and within a minute the alert worker sent the URGENT email through a local
  mail server to two addresses.
- Tests: 18 for the new checks (the exact texts, the 30-minute edge, the seven-day edge, clearing when the sweep
  finishes the job, settings, no customer details, the email and the all clear), one for each store, and one through the
  console endpoint. 24 deliberate breakages of the checks, settings, summary and both stores are all caught.

## 2026-11-28 — Decisions recorded as working assumptions, and a compliance backlog

- **Milestone 1 is accepted, and the five assumptions are confirmed.** Sandbox only, now a hard rule: no real card, UPI or
  bank money is accepted until we hold RBI payment aggregator authorisation, or a licensed payment aggregator or bank is
  the merchant of record and holds the money. The crypto side stays simulated, cards and UPI come first, the placeholder
  name `gateway-processor` stays, and the partner simulator stays until you say to retire it. No sandbox-only safeguard is
  removed.
- **Your decisions are recorded as working assumptions** in `docs/own-gateway.md` and `docs/decisions.md`, pending written
  advice from an Indian fintech lawyer and a chartered accountant. They are not legal or tax advice, and the rules and
  figures are as you gave them: the legal position (the payment aggregator route, data kept in India, PCI isolation as a
  hard launch blocker, the DPDP Act), the crypto settlement (VDA) position, the accounting treatment, and the working
  answers for questions 6, 17, 19, 22, 23, 25 and 27.
- **A compliance backlog** (`docs/compliance-backlog.md`): every launch blocker and prerequisite with an owner column
  (roles until you name people), what it blocks, and what exists today. It also holds the questions to put to the lawyer
  and the accountant in writing, and the sandbox safeguards that stay, with the tests that guard them.
- Documents only; no code changed in this entry.

## 2026-11-28 — Customer wording: "nothing was charged" only where we know it

- **The checkout page no longer claims more than we know.** "Nothing was charged" is now said only when the customer said
  no to the request, or the bank could not confirm it was them: in both cases no money was ever asked for. When the
  payment network could not be reached, the request timed out, or an approval was given up, the page says "we could not
  confirm a charge. If you were debited, it will be reversed by your bank" (and, for an approval given up, to contact the
  merchant if it has not been returned). Before, an unreachable network and a time-out also said nothing was charged,
  which we cannot know: the network may have acted without our hearing.
- A test pins both sets of messages, and a new test pays through an unreachable network and checks the page. Code
  comments that said the customer "was not charged" after a network failure were corrected.
- This is the customer wording you asked for on 2026-11-28. The lawyer still reviews all customer-facing wording
  (compliance backlog, item C9).

## 2026-11-27 — Our own gateway, milestone 1 (part 3): customers pay by card or UPI on the hosted page

- **Real payment forms.** The checkout page now has a UPI form and a card form (card number, expiry, security code,
  name) instead of a single simulated button. Details go to the gateway's own processor, which asks the simulated
  network. Netbanking and bank transfer are no longer listed, since nothing is behind them yet.
- **The bank's check.** A card that needs a one-time password shows a code form with the tries left, and a wrong code
  says so. A UPI payment shows "approve the request in your UPI app"; in the sandbox, two buttons stand in for the phone.
  The page updates by itself when the payment changes.
- **Plain words when a payment fails.** A decline, a time-out, an unreachable network and a mistyped or non-test card
  each get a short explanation with the forms back, so the customer can try again. "Nothing was charged" is said only
  where that is certain. The wording is in one place and a test fails if a decline code is added without a message.
- **Nothing typed comes back.** Fields never carry a value, the security code is masked, every form is answered with a
  redirect, and the address gets only a code from a fixed list, so a card number can never end up in a page, an address
  or a log. A test pays with a card and looks for what was typed in every response and log line.
- The sandbox shows the published test cards and UPI addresses (with what each does) on the page, and keeps a shortcut
  button that pays with the always-approved test UPI address. With the earlier simulated partner the page has no forms,
  only that button.

## 2026-11-27 — Fix: reading an order while it was being saved could fail

- Reading an order, a payment attempt or a merchant's wallets took several separate queries. A read that overlapped a
  save by another gateway instance (or a background worker) could see an order's row from before the save and its
  history from after it, and fail with "has status X but its history ends at Y". A merchant polling its order, or a
  customer's checkout page, could have hit this while an order was being processed. Each such read is now one
  consistent snapshot.
- A payment attempt now refuses to load if its status and its history disagree, as an order already did.
- Found by a test that failed once in many runs (two gateway instances paying one order). A new test reads orders and
  attempts from a second instance while payments are saved: with the old behaviour it fails every time, with the fix it
  passes.

## 2026-11-27 — Our own gateway, milestone 1 (part 2): the payment processor

- **The gateway now collects rupees itself.** A payment processor takes what a customer typed, asks the simulated card
  or UPI network, handles the bank's check (a one-time code, or approval in a UPI app), takes the money and tells the
  order. `Gateway:Fiat:Provider` chooses `Processor` (the default) or `SandboxPartner`, the earlier simulated partner,
  kept for its tests. Only the chosen one is reconciled.
- **One live attempt per order, and one charge.** Starting a new attempt ends the one still waiting; no new attempt
  can start while an approved payment is being completed; an order allows 10 attempts; an attempt never outlives the
  order's own deadline. Two customers (or two gateway instances) paying one order at once are charged once.
- **A crash or outage never loses a payment or books it twice.** Each step is saved before the next outside call. A
  background sweep ends attempts that ran out of time, captures payments the network approved, and records captured
  payments on their orders, checking first whether the order already has them. An approval that cannot be captured
  for 24 hours is given up and flagged. A customer whose payment was taken while the exchange was down still sees it
  as paid.
- **Two locks, never held together.** The order's payment lock is held while the network is asked and let go before
  the order is told; refunds take no payment lock. A test fails on any nesting.
- **Refunds and the daily report.** Refunds go back through the processor, the same refund when repeated. The
  processor's own records feed the daily report that reconciliation compares with the books; a payment the books do
  not have yet shows as a difference until the sweep records it.
- **Sandbox only, checked at startup.** The API refuses to start if any payment network is not a simulated one, if
  two serve one method, or if the new `Gateway:Processor` settings are out of range.
- The sandbox "pay" shortcuts (the merchant API and the checkout page button) now pay through the processor with the
  test UPI address that is always approved. Wrong-amount and late payments can only be simulated with `SandboxPartner`.
- A small migration (013) adds an index for finding approved payments that were not captured.

## 2026-11-27 — Our own gateway, milestone 1 (part 1): payment attempts and test networks

- Every try to pay an order is now a **payment attempt** with its full history: started, waiting for the customer's
  bank check, approved, captured, declined, expired, refunded. Only legal steps are allowed, a finished attempt never
  changes, and an order can have only one captured payment (the database refuses a second one).
- **No card number or security code is ever stored.** An attempt keeps the brand and last four digits (or the UPI
  address). The code refuses anything that looks like a card number, and so does the database, a second time.
- Two simulated payment networks, one for cards and one for UPI, take **test numbers only**. A real card number is
  refused even if it is valid, and the refusal never repeats what was typed.
- Attempts are saved in PostgreSQL (migration 012) together with their history, in one transaction. A stale copy
  cannot overwrite a newer one, and a reused attempt, payment or refund identifier is refused loudly instead of being
  mistaken for a lost race.
- Nothing uses these yet: the processor that ties attempts to orders and the checkout forms come next in this milestone.
- README test counts corrected: 574 .NET tests (36 against PostgreSQL) and 70 database checks.

## 2026-11-27 — Direction: build our own payment gateway

- Decision recorded: instead of waiting for a payment partner (question 11), we build our own payment gateway as a
  sample project, sandbox only, and scale it as a startup later. [docs/own-gateway.md](docs/own-gateway.md) holds the
  plan: what it means, what we keep and change, safety rules for payment details (test cards only; card numbers never
  stored), seven milestones, the points for your lawyer and accountant, and the assumptions to confirm.
- The partner design is kept for later. No code changed.

## 2026-11-27 — Backups and alerts in the reviewer console

- The console has a "Backups and alerts" section and two new tiles. "Open problems" counts what the alert check sees
  right now (urgent first, listed in words, checked live even while alert emails are off). "Last backup" shows how long
  ago the last one succeeded, or turns red for a failed or overdue one, with when the last good one was.
- The section lists the last seven backup attempts (result, file, size, the failure note), says whether alert emails
  are on and to how many addresses, and lists the last ten alert emails with what each reported.
- New `GET /v1/review/system` (reviewers only). Backup runs now record their size.
- Console tables keep words and badges whole on a phone and scroll sideways inside their card instead of squeezing
  columns; a tile showing text (such as an age) is no longer mistaken for a count.

## 2026-11-26 — Email alerts

- Every 5 minutes the gateway checks for held payments and new wallets waiting long for review (again, as URGENT,
  when the 24-hour limit passes), reconciliation differences, notifications given up on in the last day, and failed
  or missing backups. It emails when a problem appears or gets worse, reminds after 12 hours while problems stay
  open, and says "All clear" once when everything is resolved.
- Emails go through any SMTP server (MailKit), carry no customer details, and link to the reviewer console. Settings
  are under `Gateway:Alerts` (`To`, `From`, `Smtp:*`, intervals), checked at startup; alerts are off until `To` is set.
- The backup container records every attempt in the database, and every alert email sent is logged, so restarts and
  several instances never repeat an email (migration `011_alerts_and_backup_runs`).

## 2026-11-26 — Encrypted database backups

- A `backup` container in the Compose stack backs up the database every night at 02:30 India time and once at
  start. Each dump is restored into a scratch database and checked (balanced ledger, whole journal entries, schema,
  append-only protections, no missing rows) before it is kept, then encrypted with age to `BACKUP_AGE_RECIPIENTS`;
  the private key stays off the server. Checksums are recorded, local copies pruned after 14 days, and new ones
  optionally copied off-site with rclone (`BACKUP_COPY_TO`).
- `gateway-restore` restores a backup into a new database and checks it, for drills and recovery; it refuses the
  live database, an existing database, a wrong key and a damaged or altered file.
- The container is unhealthy after a failed backup or 26 hours without a success. CI makes a paid order, backs up,
  restores with a throwaway key and compares the copy with the live database.

## 2026-11-26 — Container image and HTTPS proxy

- `docker compose --profile gateway up -d --build --wait` starts PostgreSQL, the API in a container and an HTTPS
  proxy (Caddy) in front of it. Caddy gets and renews certificates by itself (a local authority for localhost, Let's
  Encrypt for a real domain), redirects HTTP, sets HSTS, caps request sizes, keeps checkout links out of its log, and
  answers the reviewer console and review API only from configured networks (private ones by default).
- The image runs on Microsoft's chiseled runtime with time zone data: no shell, non-root, read-only file system, no
  Linux capabilities, versions pinned. It checks its own health with `--health-check`.
- New setting `Gateway:Proxy:TrustedNetworks`: the API takes a client's address from `X-Forwarded-For` only when the
  request comes from these networks, so sign-in limits apply per real client and cannot be dodged by sending the
  header. Without it the header is ignored.
- `deploy/smoke-test.sh` checks a running stack from outside; CI builds the image, starts the stack and runs it on
  every push.

## 2026-11-26 — Reviewer sign-in with two-factor authentication

- Reviewers now have their own accounts and sign in with a password and a 6-digit code from an authenticator app.
  Reviewer API keys are no longer accepted: an API client with `Role=Reviewer` stops the API at startup, with a
  message pointing to the new setup.
- `dotnet run --project src/FiatCryptoGateway.ReviewerSetup` creates an account's settings on the reviewer's own
  computer: it shows the authenticator QR code, checks one code, and prints the username, display name, password hash
  (PBKDF2-SHA256, 600,000 iterations) and authenticator key to set under `Gateway:Review:Reviewers`.
- Every failure looks the same; five in a row pause sign-in for 15 minutes; each code works once, across instances;
  sign-in requests are rate-limited per address. Sessions end on sign-out, after 30 idle minutes or 12 hours, or when
  the account's settings change. Sign-ins, failures, pauses and sign-outs are logged (append-only with PostgreSQL,
  migration `010_reviewer_access`), and the console shows the previous sign-in and any failed attempts since.
- New endpoints: `POST /v1/review/sign-in` and `POST /v1/review/sign-out`. Review decisions are now recorded under
  the reviewer's username.
- Fixed: the console showed its Refresh and Sign out buttons before sign-in.

## 2026-11-26 — Reviewer console

- `/review` is one page for the compliance officer: held payments to approve, reject or freeze and report; frozen
  payments to release for refund; settlement wallets waiting for review; reconciliation differences, with a button
  to reconcile a finished day; merchant notifications given up on in the last 7 days; and whether the ledger
  balances. Each section shows a count, and held payments past 24 hours are flagged.
- It signs in with a reviewer key and works only through the reviewer API, so the same role check, reasons and
  review log apply. The key stays in the page's memory (no cookie, no storage), and the page signs out after 30
  minutes without activity. It loads nothing from other sites, cannot be framed, and no form submits by itself.
  `Gateway:Review:ConsoleEnabled=false` turns it off.
- New reviewer endpoints: `GET /v1/review/frozen`, `GET /v1/review/webhooks/failed` and
  `POST /v1/review/webhooks/{eventId}/retry`, which gives a given-up notification one more attempt with its
  original ID. Migration `009_failed_deliveries` adds the index behind the failed list.

## 2026-11-25 — Hosted checkout page

- Every order's `checkoutUrl` now links to a page the gateway hosts. The customer sees the merchant, the amount in
  rupees (Indian digit grouping) and the deadline in IST, chooses UPI, card, netbanking or bank transfer, and pays;
  in the sandbox the payment is simulated through the same signed provider event a real one produces. The page then
  shows the result and refreshes itself while a payment or refund is under way.
- Customers see only waiting, received, refund started, refunded or expired. Compliance holds look like any
  received payment. An unpaid order past its deadline is shown as expired and takes no payment.
- Links are HMAC-signed order IDs (no storage, no cookies). The page loads nothing from other sites, uses a strict
  content security policy with per-response nonces, and is never cached, framed, indexed or sent as a referrer.
- New settings: `Gateway:Checkout` (`BaseUrl`, `LinkSecret`, `TimeZone`) and, per merchant, `DisplayName` and
  `CheckoutReturnUrl`; all checked at startup.

## 2026-11-25 — Merchants are notified of settlement wallet changes

- Every registration, review decision and withdrawal of a settlement wallet sends the merchant a signed
  `settlement_wallet.status_changed` notification, written in the same transaction as the change. A merchant thus
  learns of a wallet it did not register while it is still cooling off. Notifications carry the merchant's statuses
  only, never screening results or a reviewer's reasons.
- The outbox now holds notifications for any aggregate (orders and wallets), each delivered in order.
  `GET /v1/review/settlement-wallets/{id}/webhooks` shows a wallet's deliveries.

## 2026-11-25 — Orders pay out only to registered wallets

- An order's crypto now goes to the merchant's active settlement wallet for the quote's network. Without one (none
  registered, or still cooling off or under review) the order is refused with `NO_SETTLEMENT_WALLET`. The order API
  no longer takes `destinationAddress`; a request that sends one is refused with `DESTINATION_NOT_ACCEPTED`.
- Each order screens the wallet again, so a wallet flagged after its approval stops receiving payments.
- This closes a gap from the consumer on-ramp model, where any API caller could name any destination per order.

## 2026-11-25 — Merchant settlement wallets

- Each merchant registers the wallet it is paid into, one per network (`/v1/settlement/wallets`). Every new wallet
  is screened. A clean one can receive payments only after a 24-hour cooling-off period, so a merchant can disable a
  wallet it did not add (for example one added with a stolen key); a risky one, or one whose screening could not
  finish, waits for a reviewer; a sanctioned one can never be approved. Merchants see neutral statuses only.
- A replacement wallet takes over the moment it becomes usable; withdrawing it before then leaves the old wallet in
  use. Only one change per network can be waiting at a time.
- Reviewers see waiting wallets with their screening and decide at `/v1/review/settlement-wallets`, each decision
  with a reason. Wallet history is append-only, and the database refuses edits to a stored wallet's address or
  screening, reopening a closed wallet, and approving a blocked one (migration `008_settlement_wallets`).
- Settings under `Gateway:Settlement` (`CoolingOffHours`, `Networks`) are checked at startup.

## 2026-11-25 — Launch stablecoins in the sandbox

- The sandbox now has every stablecoin chosen in question 13: USDT on Tron, and USDT and USDC on Polygon,
  Ethereum and Solana, with the native coins that pay their network fees (TRX, POL). Tron and Polygon addresses
  are checked in their own formats. Prices, fees and confirmation counts are illustrative.

## 2026-11-25 — Daily reconciliation (milestone item 5, part 3)

- Every morning after 06:00 India time, each provider's settlement report for the previous day is compared with
  the books by the provider's own IDs, and the day before is checked again so a movement reported a day late
  clears. Differences (missing in the books, missing in the report, amount mismatch, duplicates) are recorded for
  a person to check; the books are never changed automatically.
- Reviewers can reconcile a finished day on demand and see past runs: `POST` and `GET /v1/review/reconciliation/runs`.
- The sandbox payment provider keeps its own record of captures and refunds and publishes a daily report from it,
  so a payment whose webhook never arrives shows up as `MISSING_IN_LEDGER`.
- Runs and their discrepancies are stored append-only (migration `007_reconciliation`). Settings under
  `Gateway:Reconciliation` are checked at startup.

## 2026-11-24 — Provider references on ledger entries (milestone item 5, part 2)

- Each journal entry that records a provider's money movement now carries the provider's own record of it:
  provider, the provider's ID (payment, refund, execution or transaction), the amount and the provider's time.
  This is what daily reconciliation matches against provider reports.
- The database refuses to book the same provider movement twice for the same kind of entry, so a payment can
  never be credited twice even if a bug tried (migration `006_ledger_references`). Entries written before this
  migration keep no reference.

## 2026-11-24 — Signed merchant webhooks (milestone item 5, part 1)

- Merchants receive a signed `order.status_changed` notification for every status change they may see. Each
  notification is written in the same transaction as the order change (transactional outbox), claimed with
  `FOR UPDATE SKIP LOCKED` and a lease so two instances never send the same one, sent in order per order, and
  retried with exponential backoff before being recorded as given up. Migration `005_merchant_webhooks`.
- Each merchant client takes `WebhookUrl` (HTTPS, or HTTP to localhost) and `WebhookSecret` (at least 32
  characters, from an environment variable or secret store). Invalid settings stop startup, and so do delivery
  settings under which a lease could expire mid-batch.
- `GET /v1/review/orders/{id}/webhooks` shows reviewers each notification's delivery state.
- The merchant view now numbers events 1, 2, 3 ... on its own: gaps in the internal numbering could have
  shown that hidden compliance steps happened.
- The API's service registration moved into `AddGatewayApi`, and the startup-settings tests now run the
  host's own checks on those registrations without starting a host. Starting a host that is meant to fail
  raced with its disposal on another thread and made those tests fail rarely (`ObjectDisposedException`).

## 2026-11-24 — Merchants no longer see compliance detail

- Fixes a tipping-off risk introduced with the review queue: the merchant order API showed statuses such as
  `Frozen` and reasons such as `FROZEN_AND_REPORTED`. Merchants now see one `OnHold` step for review, rejection
  and freezing, and `REFUND_STARTED` for a release. Reviewers still see everything.

## 2026-11-24 — Live-credential guard and partner design (milestone item 4, part)

- `LiveCredentialGuard` refuses, at startup, any provider configured for a non-test environment, a non-test
  or non-HTTPS URL, a live-looking key, or a provider with no installed adapter. Messages never show key
  values. Provider settings live at `Gateway:Providers:<name>`.
- `docs/partner-integration.md`: the proposed partner interface, how the three flows map onto it, questions
  for each candidate, and the environment variables to set. The partner adapter itself waits for the choice
  of partner (decision 11).

## 2026-11-24 — Cumulative limits and country rule (milestone item 3)

- Per-customer limits over a rolling 24 hours and 30 days for each KYC level, on top of the per-payment limit
  (placeholders: basic 1,000 / 2,000 / 5,000 USD, full 10,000 / 20,000 / 50,000 USD). Expired and refunded
  orders do not count. New rejection codes `DAILY_LIMIT_EXCEEDED` and `MONTHLY_LIMIT_EXCEEDED`.
- Order creation is serialised per customer across instances, so simultaneous orders cannot exceed a limit;
  a test races three orders on two instances.
- The hard-coded blocked list is replaced by `Gateway:Compliance:CountryMode` (`AllowList` by default) and
  `Gateway:Compliance:Countries`, which replaces the default (India only) instead of adding to it.
  `BlockedCountries` is gone.
- Compliance settings are validated at startup. Sandbox customers are now Indian residents, plus
  `cust_foreign` (United Kingdom). Migration `004_customer_limits.sql` adds an index for the totals.

## 2026-11-24 — Reviewer queue and audit trail (milestone item 2)

- Reviewer API keys (`Role: Reviewer`) and the `/v1/review` endpoints: a queue of held orders, longest-waiting
  first, with screening reasons and a 24-hour overdue flag; approve, reject, freeze and release decisions.
- Money from a rejected order is now frozen and reported (decision: freeze and report). The new `Frozen` state
  records the report reference; a refund needs a later, reasoned release. The direct rejected-to-refund path
  is gone, in code and in the database (migration `003_review_queue.sql`).
- Every review action is kept in an append-only log with reviewer, reason and time; compliance decisions are
  append-only too.
- The whole-ledger balance view moved to `/v1/review/ledger/balances`, because it shows every merchant.
- The check that the database's state machine matches the code now runs against a real migrated database.

## 2026-11-24 — PostgreSQL storage (milestone item 1)

- New `FiatCryptoGateway.Persistence.Postgres` project: PostgreSQL stores for quotes, orders, order history,
  compliance decisions, the ledger, idempotency keys and the webhook inbox.
- Each order step is now saved in one transaction with the journal entries it caused. Previously the ledger
  entry and the state change were two separate writes, so a crash between them could have recorded an
  entry twice on retry.
- Safe with several API instances: a per-order advisory lock across the provider call, plus a row lock and
  version check on save. A test races two instances on one order.
- Migration `002_persistence.sql`; the API can apply migrations at startup. Every compliance decision,
  including the screening before payment, is kept in order and cannot be changed.
- Storage is selected with `Gateway:Storage:Provider` (`InMemory` by default, or `Postgres`).

## 2026-11-24 — Sandbox foundation

- .NET 10 solution: Domain, Application, Sandbox and API projects, with unit and API tests.
- Assets: all 156 circulating ISO 4217 currencies (list of 2026-01-01) with official minor units; crypto
  assets identified by symbol and network, with the asset their network fees are paid in.
- Money with explicit rounding directions; quotes with fresh, no-look-ahead price routes, fee, spread,
  network fee, limits and expiry.
- On-ramp order state machine with refunds for late or wrong payments, manual review and failure states.
- Double-entry ledger balanced per asset; postings for payment, purchase, send and refund.
- Compliance rules (KYC level and limits, blocked countries, sanctions, wallet risk, review threshold)
  that fail closed and avoid tipping off.
- HTTP API: API-key authentication with hashed keys, idempotent order creation, signed and deduplicated
  payment webhooks, per-client isolation, sandbox simulators, background processing worker.
- Sandbox-only safety gate: production settings stop startup.
- PostgreSQL schema enforcing the ledger, state-machine and uniqueness rules, with a migration runner and
  constraint tests; Docker Compose for local development; CI with .NET, database and secret-scan jobs.
- No real provider, credential or money is involved.
