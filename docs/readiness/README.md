# Launch readiness pack (milestone M7)

What stands between this sandbox and a first real merchant, in the order it has to happen. Written 2026-12-20, brought up to
date on 2026-12-24 at commit `332d735`. The detail is in three companion documents and the compliance backlog:

- [security-review.md](security-review.md): what the code already protects, and eight gaps (S1 to S8).
- [load-test.md](load-test.md): 56 whole payments a second on one small machine with PostgreSQL, none failed, and the
  test to repeat on the launch hosting.
- [monitoring.md](monitoring.md): what the gateway already alerts on, and what to add (M1 to M6).
- [../compliance-backlog.md](../compliance-backlog.md): every licensing, policy, privacy, accounting and launch item
  (A1 to E5), with its owner.

## Where it stands

The sandbox takes card, UPI and stablecoin payments, runs risk rules, refunds and disputes, pays merchants in
stablecoins or rupees, keeps balanced books, reconciles daily, alerts a person and runs in containers behind HTTPS. It
is well tested (unit, API, PostgreSQL and database constraint tests in CI). Netbanking and bank transfer (M5) are
built, and most of merchant onboarding (M6): merchant accounts kept by the gateway, a merchant's own page with its
payments, refunds and disputes, and business checks a reviewer decides before a merchant can take payments. Still to
build in the sandbox: the rest of M6.

None of that is the hard part. **A first real merchant waits on a licensed route for the money (A1), and nothing
else can be finished until that is chosen**, because the partner decides how card data, payouts, KYC and much of the
compliance work are done.

## The path to a first real merchant

### 1. Before any business use

| Item | What | Owner |
|---|---|---|
| Employer permission | Your Coats employment agreement (clause 1.7) needs written permission for outside business work. Get it in writing first. | You |
| Company | A private limited company, which a licensed partner, StartupTN and Startup India (DPIIT) all expect. | You; a company secretary |
| Repository | Decide whether the code stays public (S5); trademark search before using any name in public (E1). | You; Lawyer |

### 2. Choose the route for the money (decides everything after it)

| Item | What | Owner |
|---|---|---|
| A1 | A licensed payment aggregator as partner (the realistic route), rather than RBI authorisation of your own. | You; Lawyer |
| A2, S1 | Card fields on the partner's hosted page or certified hosted fields, so the gateway never sees card numbers. | Engineering with the partner |
| A8 | Rupee payouts through the same partner, with account-ownership checks. | You; Lawyer |
| B1, B2 | Only if the crypto side stays at launch: FIU-IND registration as a virtual digital asset service provider and a named principal officer, and a lawyer's written view that the stablecoin flows have a legal route at all, above all any that cross borders. A rupee-only first launch avoids this step. | You; Lawyer |

### 3. Policies and people

| Item | What | Owner |
|---|---|---|
| C1, B3 | AML/KYC policy and the suspicious-transaction process. | You as compliance officer; Lawyer |
| A5, A6 | A named grievance officer, and a written incident process. | You |
| C2 to C4, C11 | Privacy notice, retention schedule and deletion process under the DPDP Act. | Lawyer; You |
| A7, C10 | Merchant checks (KYB) and the final merchant limits. The checks themselves are built (M6); the policy for what a reviewer accepts and the final limits are not. | You; Lawyer; Accountant |
| D1 to D8 | The accountant signs off the books, GST on fees, credit notes, records kept 8 years and a month-end report. | Accountant; Engineering (D6) |
| E3, E4 | Two people on alerts, an out-of-hours owner, and who checks the console each morning. | You |

### 4. Hosting and engineering

| Item | What | Owner |
|---|---|---|
| C5, C6, S7 | Hosting in India, with payment data, backups and every vendor in India, and secrets in the host's secret store. | You (choose); Engineering |
| C7, C8 | Off-site encrypted backups in India, with a restore drill every quarter. | You; Engineering |
| S2, S3 | Rate limits on checkout pages and per API key; a health check that includes the database. | Engineering |
| M1 to M6 | Uptime check, metrics, searchable logs, out-of-hours alerts and a runbook. | Engineering; You |
| S6 | Automatic dependency updates. | Engineering |
| Partner integration | Replace the sandbox provider with the partner's API (see [../partner-integration.md](../partner-integration.md)). | Engineering |
| Load test | Repeat on the launch hosting with one test instrument per worker and an agreed target ([load-test.md](load-test.md)). | Engineering |
| S8 | An independent penetration test, with its findings fixed. | You (book it); Engineering |

### 5. Launch

A pilot with one merchant you know, low limits, a rupee-only flow and both people on call for the first weeks. The
launch date is set only once step 2 is settled (E5).

## For StartupTN and investors

The honest summary is: a working, well-tested sandbox of an Indian payment gateway, with a clear and short list of
engineering work before launch, and a launch that waits on a licensed partner and the compliance items above. Pitch the
rupee-first merchant flow, with stablecoins as a later option once B1 and B2 are settled, because crypto is an
unregulated and risky area in India today and many schemes and partners will be wary of it.
