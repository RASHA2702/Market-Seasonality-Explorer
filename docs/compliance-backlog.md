# Compliance backlog: what stands between the sample and real money

**WORKING ASSUMPTIONS pending written advice from an Indian fintech lawyer and a chartered accountant. Not legal or tax
advice.** Every rule, figure and period below is as you gave it (see [own-gateway.md](own-gateway.md) and
[decisions.md](decisions.md)); I have not checked any of them. These are **backlog items, not code**, unless the status
says that something is built.

Last updated: 2026-12-07.

## How to read it

- **Owner** is who is accountable for getting the item done, then who must help. Owners are **roles until you name
  people**; each name is yours to fill in.
  - **You**: the founder, and the compliance officer for now (decisions.md, question 6).
  - **Lawyer** and **Accountant**: the Indian fintech lawyer and the chartered accountant you will engage.
  - **Board**: the board of directors, which approves policies.
  - **Engineering**: code and tests in this repository, which I do.
  - **Assessor**: a PCI DSS assessor, to be appointed.
  - **Partner**: the bank or licensed payment aggregator, if that route is chosen.
- **Blocks** is what may not happen until the item is done: **real money** (any real card, UPI or bank payment), **real
  crypto** (any real stablecoin settlement), **real merchants**, **public use** (a public name, domain or announcement) or
  **launch**.
- **Status** says what exists today, so nothing is claimed that is not built.
- No item is done until the adviser named in its owner column has confirmed it in writing.

## A. Moving rupees

| ID | Launch blocker | Blocks | Owner | Status and next step |
|----|----------------|--------|-------|----------------------|
| A1 | **Payment aggregator route.** Either RBI payment aggregator authorisation (non-banks: ₹15 crore net worth at application and ₹25 crore by the end of year 3, as you gave them), or a licensed payment aggregator or bank as merchant of record that holds the money. We do not hold customer money ourselves. | Real money | You (choose the route); Lawyer (confirm the category, figures and dates) | Decision needed. The guards that keep the gateway in the sandbox are built (section G). |
| A2 | **PCI isolation.** Card fields on an isolated, certified origin, or a certified provider's hosted fields. Our own card fields count as handling card data. | Real money (cards) | Engineering (build, once A1 is chosen); Assessor (confirm the scope) | Not started. Today the card form is on our own page and takes only published test cards; any other number is refused and never stored. |
| A3 | **Escrow account with a bank**, only if we ever hold funds ourselves. Not needed on the licensed-partner route. | Real money, if we hold funds | You; Lawyer; the bank | Not started. |
| A4 | **Settlement timelines**, only if we hold funds ourselves: how soon merchants must be paid, and what we promise them. | Real money, if we hold funds | Lawyer (what the rules require); You (decide); Engineering (settings) | Not started. Payout scheduling is milestone M4. |
| A5 | **Grievance officer.** A named person, with a published contact and response times, shown on the checkout page and in merchant documentation. | Real money | You (name the person); Lawyer (what must be published) | Not started. The checkout page shows no grievance contact today. |
| A6 | **Incident reporting.** A written process: what counts as an incident, who is told (regulator, partner, merchants, customers), how fast, and a record of each. | Real money | You (name an incident lead); Lawyer (what, to whom, how fast) | Not started. Alerts email people about stuck payments (built 2026-11-28), failed backups and the like; that is detection, not reporting. |
| A7 | **Merchant verification (KYB).** Business checks on every merchant before it takes real payments, with a higher limit tier only after full KYB. | Real merchants | You (policy); Engineering (tier settings in M2, onboarding in M6); a KYB vendor to choose (question 18) | Partly built 2026-11-28: the higher limit tier exists, and you mark a merchant verified by hand in a setting (`Gateway__Risk__VerifiedMerchants`); nobody is by default. No verification process yet (M6). |
| A8 | **Paying merchants in rupees** (crypto to fiat, M9): the same route question as A1 for payouts, and proving that a merchant owns the bank account or UPI address it names. | Real money | You (choose the route); Lawyer (what each step needs); Partner | Started in the sandbox (M9, 2026-12-01): the quote, the payment's states and the books exist, and (2026-12-02) a simulated sale and payout, with retries, drive a payment to the merchant's bank account or UPI address; such a payment is stored in PostgreSQL and created through the merchant API (2026-12-02). The merchant's bank account or UPI address is checked with a simulated partner, compared by name with the merchant, cooled off for 24 hours and reviewed when it is not clearly the merchant's own. Complete in the sandbox (M9 slice 2, 2026-12-02): stored in PostgreSQL, registered by API, decided by a person in the console, with an alert when one waits too long. Still to do before real money: a real partner's check of the account and its holder, and the policy in A10. |
| A9 | **Payout limits and charges are placeholders.** The limits and charges of UPI, IMPS, NEFT and RTGS in the settings are mine, not the banks' or the regulator's. A payout over a network that cannot take it fails, and one over a network that charges more than we billed costs us the difference. | Real money | Partner bank (the real limits, charges and cut-off times); Engineering (settings) | Placeholders only (M9, 2026-12-01). Not to be used for real money until the partner's own figures replace them. |
| A10 | **Whose account a merchant may be paid into.** An account whose holder's name is not the merchant's waits for a reviewer. The rule for what a reviewer may accept (the proprietor's personal account, a group company, a parent company), what proof they ask for and what is refused outright is a policy; so is whether a merchant may ever be paid into a third party's account. The name comparison is a screening aid, not an identity check. | Real money | You (policy, as compliance officer); Lawyer (what the rules allow); Partner bank (what it checks itself) | Not decided (M9, 2026-12-01). Today every non-matching account waits for a person, and a reviewer's reason is kept. |
| A11 | **Payouts that cannot be delivered** (M9): when the merchant's bank sends a payout back, or the merchant or a reviewer withdraws the account after the customer has paid, the rupees stay on the gateway's side, owed to the merchant, until a person decides. How long they may be held, whether they must go back to the customer after a time, what the merchant must be told and when, and who may send them to another of the merchant's accounts are policy questions; if we ever hold funds ourselves, the settlement timelines in A4 apply too. | Real money | Lawyer (what the rules require); You (policy); Engineering (the reviewer's action, M9 slice 6) | Built in the sandbox (M9, 2026-12-02): such a payout is never sent again on its own, the merchant sees the failure and its reason, and the books show the rupees still owed. A reviewer can send it again, or to the account the merchant has in use now (never one still cooling off), with a reason that is kept. Returning the rupees to the customer, and any time limit on holding them, are not built: they wait for the policy answers. |
| A12 | **Cards issued abroad** (M2): whether taking a card issued outside India for an Indian merchant is a cross-border payment that needs its own authorisation (for example the payment aggregator's cross-border route), and which countries, if any, should then be allowed. | Real money from cards issued abroad | Lawyer (what the rules require); You (which countries) | Built in the sandbox (M2, 2026-12-02): a card issued outside India, or whose country is not known, is declined before the card network is asked (`Gateway:Risk:AllowedCardIssuerCountries`, IN). Widen the list only on the lawyer's advice. |
| A13 | **Refunding a payment held for risk** (M2): a card or UPI payment the risk rules held (large, or taken after several declines) can be refunded by a reviewer without a report, when the compliance screening found nothing against it. Whether a suspected-fraud payment must still be reported (and to whom), and how long the evidence is kept, are for the lawyer. | Real money | Lawyer (what must be reported); You (as compliance officer) | Built in the sandbox (M2, 2026-12-02): the refund needs a reason that is kept with the reviewer's name; a payment the screening held is refused and keeps the reject, freeze and report path, in the code and in the database. |
| A14 | **Refunds paid before the merchant pays them back** (M3): when a merchant refunds a payment it has already been paid for, the gateway's processor returns the money to the customer at once and the merchant owes it to the gateway from then on, up to a limit. Whether a payment aggregator may pay a refund out of its own or the escrowed funds before recovering it from the merchant, how it must be recovered (from the next settlements, or by invoice), what happens when a merchant does not pay it back, and whether the limit should be lower, higher or per merchant, are for the lawyer and you. | Real money | Lawyer (what the rules allow); You (the limit and the recovery policy); Engineering (recovery from settlements, M4) | Built in the sandbox (M3, 2026-12-07): refunds through the merchant API, full or in parts, card or UPI; what each merchant owes is counted, pending refunds included, and capped at ₹50,000 (`Gateway__Refunds__MaxOwedByMerchant`, a placeholder). Recovery from later settlements is not built (M4), so in the sandbox the cap works as a limit for all time. |
| A15 | **The refund window and how fast a refund must arrive** (M3): a merchant may refund for 180 days after a payment (`Gateway__Refunds__WindowDays`). Whether the card networks' or NPCI's rules set another window, how soon a refund must reach the customer, and what the customer must be told while it is on its way, are for the lawyer and the partner. | Real money | Lawyer; Partner (its networks' rules); You (the policy) | A setting only (M3, 2026-12-07). In the sandbox a refund reaches the simulated network at once, or waits for the background sweep if the network cannot be reached. |
| A16 | **Card disputes (chargebacks)** (M3): when a customer's bank disputes a card payment, the card network takes the amount back at once and the merchant owes it to the gateway while the dispute runs. Which rules set the merchant's deadline to answer (7 days assumed) and what evidence counts; whether the gateway may hold the merchant liable before the outcome, and how it recovers the amount; what the merchant and the customer must be told; and what to do with a dispute of a payment whose order has not completed (the crypto may already be on its way to the merchant). | Real money | Lawyer (the rules); Partner (its networks' rules and deadlines); You (the policy) | Built in the sandbox (M3, 2026-12-08): disputes of card payments of completed orders arrive, are booked as owed by the merchant, are shown to the merchant and block later refunds. A dispute of an order not yet completed is refused. Evidence, outcomes and deadlines come with 3c. |

## B. Crypto settlement (VDA)

| ID | Launch blocker | Blocks | Owner | Status and next step |
|----|----------------|--------|-------|----------------------|
| B1 | **FIU-IND registration** as a virtual digital asset service provider (assumed). | Real crypto | You (apply); Lawyer (confirm that it applies, and the steps) | Not started. |
| B2 | **Principal officer**, named. | Real crypto | You (appoint); Lawyer (what the role requires) | Not started. Today you act as compliance officer for review decisions (question 6). |
| B3 | **Suspicious-transaction process:** how a case is spotted, reviewed, reported and recorded. | Real crypto | You (as compliance officer); Lawyer (what is filed, with whom, how fast); Engineering (tooling) | Partly built: held payments, the reviewer console, freeze-and-report with a report reference, and a log that cannot be changed. Filing a report is not built. |
| B4 | **KYC of paying customers on the crypto leg, and sanctions screening.** | Real crypto | Lawyer (who must do it when a partner sends the crypto); Partner or a vendor to choose (question 18) | Partly built: simulated KYC levels with limits, and simulated wallet and sanctions screening. No real vendor. |
| B5 | **TDS under section 194S** (1%, may arise on the crypto leg): who deducts it in our flow, and a configurable deduction line on the ledger, off in sandbox. | Real crypto | Accountant (who deducts, when, how it is filed); Engineering (the ledger line) | Not started. The question to the accountant is open. M9 adds a second place it may arise: the sale of the customer's stablecoin for rupees is its own entry in the books (`CRYPTO_SOLD`), so a line can be added there; none is. |
| B6 | **Merchant tax note:** merchants bear 30% tax on VDA income with no loss set-off, stated in merchant documentation as information, not advice. | Real merchants | Accountant (the wording); Engineering (the documentation) | Not started. |
| B7 | **Auditable conversion record:** each conversion's rate and time recorded and kept. | Real crypto | Engineering (check and complete); Accountant (what must be kept) | To check. Quotes carry a rate and a time; to confirm they are kept with each conversion in the ledger work. |
| B8 | **Receiving customers' stablecoins** (customer pays in crypto, M8): screening the paying wallet, the Travel Rule data on inbound transfers, limits for inbound crypto, and whether receiving and selling it fits the VDA position or must be done by the licensed partner. We never hold crypto ourselves. | Real crypto | Lawyer (the position); Partner; Engineering (screening and data fields) | Built in the sandbox only (M8, 2026-12-01): a customer can pay in a stablecoin on a simulated network; the paying wallet is screened once the deposit is confirmed, a risky or blocked wallet is held or rejected like a card payment, and the customer's limits count payments in crypto. Not built: the Travel Rule data on inbound transfers, per-merchant limits for payments in crypto, and the position on whether we may receive and sell it. |
| B9 | **Refunds too small to send** (M8): when a customer's transfer is worth no more than the network charges to send it back, nothing is sent and the amount stays on the books as funds held for the customer. What happens to it (returned another way, held until claimed, or taken as income after a set time) is a policy and an accounting treatment. | Real crypto | Accountant (the treatment); Lawyer (what the customer must be told); Engineering (a way for a person to resolve it) | Not decided. Such a payment shows as refund pending to the merchant, and raises a warning every 12 hours until it is resolved. |
| B10 | **Selling the customer's stablecoin for rupees** (M9): GST on the spread (the gateway's margin on the sale) and on the fee, TDS on the sale, and how the exchange's gain or loss against the quoted price should be shown (it is booked as revenue or an expense: the merchant's rupees are fixed in the quote). Also whether the customer, the merchant or the gateway is the seller of the crypto, and whether paying a merchant in rupees for crypto a customer sent from outside India raises foreign-exchange questions. | Real crypto; real money | Accountant (GST, TDS, the treatment); Lawyer (who sells, and the foreign-exchange question); Partner | Built in the sandbox only (M9, 2026-12-01). The spread is 0.5%, charged once on the sale, with GST on the fee only: both are my assumptions, not positions. |

## C. Policy, privacy and data

| ID | Launch blocker | Blocks | Owner | Status and next step |
|----|----------------|--------|-------|----------------------|
| C1 | **AML/KYC policy** (question 6): board approved; KYC, KYB, sanctions screening, monitoring, suspicious-transaction reporting and 5-year record keeping, drafted from the RBI KYC Direction. | Real money; real crypto | Board (approve); Lawyer (review); Engineering (first draft, when you ask) | Not drafted. |
| C2 | **DPDP privacy notice**, shown to customers and merchants. | Real merchants; public use | Lawyer (content); You (publish); Engineering (links) | Not started. |
| C3 | **DPDP retention schedule:** what is kept, for how long and why. It has to fit the 5-year AML period and the 8-year accounting period. | Real merchants | Lawyer and Accountant (the periods); You; Engineering (enforcement) | Not started. Today the database keeps everything, and backups on the server are deleted after 14 days. |
| C4 | **DPDP deletion process:** how a person asks, what is deleted and what must be kept. | Real merchants | Lawyer (what is required); You (owns the process); Engineering (tooling) | Not started. Open point: the ledger, order history and logs cannot be changed or deleted by design, so a deletion duty may need another way, for example removing who it was but keeping the record. |
| C5 | **Payment data kept in India:** the database, the backups and every vendor that touches payment data. | Real money | You (choose hosts and vendors); Lawyer (confirm what counts) | Not started. The gateway runs locally today. |
| C6 | **Hosting in India:** provider and region, and whether to use its managed database and secret store (question 23). | Real money | You (choose); Engineering (deploy) | Decision needed. The container and HTTPS setup is built and tested. |
| C7 | **Encrypted off-site backups in India,** with the `age` private key held by two people. | Real money | You (name the two holders and choose the storage); Engineering (set up the off-site copy) | Partly built: nightly encrypted backups, each restored and checked before it is kept, with an optional off-site copy. No host, and no named key holders. |
| C8 | **A restore test every quarter,** with a record of each. | Real money | You (name who runs it); Engineering (a record of drills) | Partly built: the restore command exists. Nothing is scheduled and no drill is recorded. |
| C9 | **Review of customer-facing wording:** declines, holds, refunds, terms. | Public use | Lawyer | "Nothing was charged" is now said only where we know it is true (built 2026-11-28). The wording itself is for the lawyer to review. For payments in crypto (2026-12-01) the wording to review is in the page for them: that a wrong or late transfer is returned, not completed; that the network fee is kept from what is returned; that a transfer seen in time is honoured even if noticed late; and "send only that coin on that network". |
| C10 | **Merchant limits** (question 19): the cap on one payment, the daily limit, the tries limits and the higher tier for verified merchants; the final numbers are set by the lawyer and the accountant. | Real money | Lawyer and Accountant (the numbers); You (decide); Engineering (settings) | Placeholder values built 2026-11-28; every one is a setting (`Gateway:Risk`). |
| C11 | **Merchants' bank details as personal data.** A merchant's bank account or UPI address, and the name the bank holds on it, may be personal data (a proprietor's own account). The design keeps them at the payout partner: the gateway keeps the partner's reference, a masked form (last four digits, or the first character and the handle) and, for reviewers, the holder's name. What the retention schedule and the deletion process (C3, C4) say about the holder's name, and what the partner's contract says about the details, are for the lawyer. | Real merchants | Lawyer; Engineering | Built that way in the sandbox (M9, 2026-12-01); nothing real is kept. |

## D. Accounting and tax

| ID | Launch blocker | Blocks | Owner | Status and next step |
|----|----------------|--------|-------|----------------------|
| D1 | **Client funds are a liability, never revenue; our revenue is only the fee.** Ledger accounts "funds held for customers" and "payable to merchants", kept apart from our own funds. | Real money | Accountant (signs off the chart of accounts); Engineering (build) | Built 2026-11-28: the two liability accounts replace the old single one, and a test checks that customer money reaches revenue only through the named fee lines. The accountant still signs off the chart of accounts. |
| D2 | **GST at 18% on our fees,** the fee and the GST as separate lines on every settlement report and invoice. | Real money | Accountant (confirm the rate, the base, the invoice format and the registration); Engineering (settings and lines) | Partly built 2026-11-28: the rate is a setting, and the quote and the ledger show the fee and the GST apart. Settlement reports and invoices are not built (merchant statements come with M4). Open: on top of the fee or inside it, the spread, and rounding. |
| D3 | **Credit notes:** whether a refund must reverse the fee and its GST in the same period, with a credit-note record. | Real money | Accountant; Engineering | Working assumption (M3, 2026-12-07): when a merchant refunds a payment after it was paid, the gateway keeps its fee and the GST on it, so no credit note is raised and the books show only the refund and what the merchant owes. The accountant must confirm this, or say what must be reversed and how, before real money. A refund made before the purchase (late, wrong-amount, held or rejected payments) takes no fee or GST, so there is nothing to reverse. |
| D4 | **Interest or float income** treated as taxable service income, to be confirmed. | Real money, if we hold funds or earn interest | Accountant | The question is open. |
| D5 | **Records kept immutable for at least 8 years** (the accountant to confirm). | Real money | Accountant (confirm the period and what immutable must mean); Engineering (archive and retention); You | Partly built: the ledger, order and attempt histories, review decisions and logs cannot be changed or deleted in the database. No archive, no retention setting, and backups on the server are deleted after 14 days. |
| D6 | **Month-end reconciliation report:** customer funds in = merchant payable + fees + GST + refunds in flight. | Real money | Engineering (build); Accountant (format and sign-off) | Not started. The daily reconciliation against the processor's report exists. |
| D7 | **What merchants owe for refunds** (M3): a refund paid to the customer after the merchant was paid is booked as money the merchant owes the gateway (`assets:receivable_from_merchants`), paid out of the processor's clearing account. How that debt is shown, when it is recovered (M4) and how one a merchant never pays is written off are for the accountant. | Real money | Accountant (the treatment); Engineering (recovery, M4) | Built in the sandbox ledger (M3, 2026-12-07); a test checks each refund's entry. Recovery and write-off are not built. |
| D8 | **Chargebacks in the books** (M3): the amount a card network takes back when a customer's bank disputes a payment is booked at once as money the merchant owes (`CHARGEBACK`: `assets:receivable_from_merchants`, paid out of the processor's clearing account). Whether the fee and its GST are kept or reversed when a dispute is lost, how a dispute fee (none in the sandbox) is shown and taxed, how the amount is shown while the dispute runs, and how one a merchant never pays is written off, are for the accountant. | Real money | Accountant (the treatment); Engineering (outcomes, 3c; recovery, M4) | Built in the sandbox ledger (M3, 2026-12-08); a test checks each dispute's entry and the daily reconciliation matches it. Outcomes, recovery and write-off are not built. |

## E. Naming, cover and launch

| ID | Launch blocker | Blocks | Owner | Status and next step |
|----|----------------|--------|-------|----------------------|
| E1 | **Trademark search** before any public use of the name or domain (question 22). | Public use | Lawyer; You | Not started. The placeholder `gateway-processor` stays until it is cleared. |
| E2 | **Repository rename,** only after E1, keeping a redirect (question 25). | Public use | You | Waits for E1. |
| E3 | **Alert cover:** alerts to at least two people, a named out-of-hours owner and an escalation path (question 27). | Launch | You (name the people and the path); Engineering (settings) | Partly built: email alerts with reminders and an all-clear. No people are named and nothing escalates. |
| E4 | **Morning check owner:** who looks at reconciliation differences, failed notifications and backup status each day. | Launch | You | Partly built: the console shows all three on one page. Nobody is named. |
| E5 | **Launch date.** None until A1 is settled. | Launch | You | Not set, on purpose. |

## F. Questions to put to your advisers in writing

**[Lawyer]**

1. Is the company a payment aggregator under the RBI Directions 2025 for the rupee flow? Which route fits: its own
   authorisation, or a licensed partner as merchant of record? Are the net-worth figures and dates right?
2. If we hold funds ourselves: which escrow, settlement-timeline, grievance-officer and incident-reporting rules apply?
3. Is the company a virtual digital asset service provider under the anti-money-laundering law when a licensed partner sends
   the crypto? What do FIU-IND registration, the principal officer and suspicious-transaction reporting require, and how
   fast?
4. PCI DSS: what is in scope, and does a certified provider's hosted card fields avoid it for real cards?
5. DPDP: what the privacy notice, the retention schedule and the deletion process must say, how they fit the 5-year AML
   period and the 8-year accounting period, and what must stay in India.
6. What the checkout page must show (terms, privacy notice, refund policy, grievance contact), and what a customer may be
   told when a received payment is refunded after a hold.
7. Review of the draft AML/KYC policy, and the trademark search for the name and domain.
8. Crypto to fiat (a customer pays stablecoins, the merchant is paid rupees): which authorisations cover receiving the
   customer's stablecoins, selling them and paying rupees out, which of those steps a licensed partner must perform, and
   what Travel Rule duties arise for inbound transfers. The same for a crypto-funded card, if that is ever wanted.
9. Refunds after the merchant is paid (M3): may a payment aggregator pay a customer's refund before the merchant has paid it
   back, from which funds, and how must it be recovered? Do the card networks' or NPCI's rules set the refund window (180
   days today) or how fast a refund must reach the customer?
10. Card disputes (M3, A16): which rules set the merchant's deadline (7 days assumed) and the evidence; may the gateway hold
    the merchant liable for the disputed amount before the outcome, and how must it recover it; what must the merchant and
    the customer be told; and what should happen to a dispute of a payment whose order has not completed?

**[Accountant]**

1. Who deducts the 1% TDS under section 194S in our flow, when, and how is it filed?
2. GST at 18% on our fees: on top of the fee or inside it? Does it apply to the spread? How is each invoice's GST rounded
   (the gateway rounds up to the smallest unit)? Which invoice format and registration? How are credit notes shown?
3. Is interest or float income taxable service income?
4. How should customer money in transit and merchant payables appear in the books, and which chart of accounts for the two
   ledger accounts?
5. Is 8 years right, and what does immutable have to mean?
6. The wording of the 30% VDA tax note for merchants.
7. The format of the month-end reconciliation report.
8. Refunds after settlement (M3): may the gateway keep its fee and the GST on it when a merchant refunds, with no credit
   note, or must the GST be adjusted? How should what a merchant owes for refunds be shown, and written off if it is never
   paid?
9. Chargebacks (M3, D8): how should the amount a card network takes back during a dispute be shown, what happens to the fee
   and its GST when a dispute is lost, and how are a dispute fee and an unpaid chargeback treated?

## G. Safeguards that stay

You asked that no sandbox-only safeguard be removed. Each is built and has tests, so a test fails if one stops working.

| Safeguard | What it does | Tests |
|-----------|--------------|-------|
| Safety gate | Startup refuses any `Gateway:Mode` but Sandbox, and any `Gateway:AllowRealFundsMovement` but false. | `StartupSettingsTests.ProductionSettings_StopStartup` |
| Live credential guard | Startup refuses a provider setting that is not Test, is not on its declared HTTPS test host, or carries a key that looks live. | `LiveCredentialGuardTests`, `StartupSettingsTests.LiveProviderSettings_StopStartup` |
| Payment rail guard | Startup refuses any payment network that is not a simulated one, two for one method, or none. | `ProcessorSettingsTests` (`ARailThatIsNotASandboxRail_IsRefused_ByName`, `TheGateway_RefusesToStart_WithARailThatIsNotASandboxRail`) |
| Test instruments only | Only the published test cards and UPI addresses are accepted. Any other number, even a valid-looking one, is refused before it is stored or logged. | `SandboxPaymentRailTests`, `PaymentProcessorTests`, `CheckoutPaymentTests` |
| No card number kept | A stored payment instrument holds a brand, the last four digits and a label; the code refuses a label or brand that looks like a card number. A test pays with a card and searches every response and log line for what was typed. | `CheckoutPaymentTests` |
