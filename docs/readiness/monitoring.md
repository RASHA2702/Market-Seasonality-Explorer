# Monitoring plan (milestone M7)

What the gateway already tells a person when something goes wrong, what it does not, and what to add before a first
real merchant. Written 2026-12-20, at commit `2b5b7d5`; checked again on 2026-12-24.

## The short answer

The gateway is good at telling a person about **money that is stuck**: every five minutes it checks for held payments,
stuck payments, unconfirmed payouts, disputes near their deadline, failed webhooks, reconciliation differences and old
backups, and emails what is new. What it lacks is a view of **the service itself**: whether it is up, how fast it is,
and how often payments are declined. Those need an uptime check, metrics and a place to keep logs.

## What the gateway already reports

### Email alerts (`Gateway:Alerts`)

Off until `Gateway__Alerts__To` is set. Every `CheckIntervalMinutes` (5) the gateway looks for problems, emails only
the new or worse ones, reminds after `RemindAfterHours` (12) while they last, and says when they are cleared. Alert
texts carry short IDs and counts, never customer details.

| What it watches | Raised when (setting, default) |
|---|---|
| Payments held for review, wallets, payout accounts and merchants' business checks waiting | Waiting `ReviewWarnAfterHours` (18 h), and again when the review limit passes |
| Card or UPI payments approved but not captured, or captured but not recorded | Stuck `StuckPaymentAfterMinutes` (30 min) |
| Card disputes | The merchant has `DisputeDeadlineWarnHours` (48 h) or less to answer, or a dispute stays open past its deadline |
| Refunds not confirmed by the network | Pending `RefundPendingAfterMinutes` (60 min) |
| Approvals that lapsed without capture | A report over `LapsedApprovalReportDays` (7 days) |
| Customers' crypto deposits not confirmed | `DepositUnconfirmedAfterMinutes` (120 min) |
| Rupee payouts not confirmed | `RupeePayoutUnconfirmedAfterMinutes` (120 min) |
| Webhooks to merchants that could not be delivered | After the retries are used up |
| Daily reconciliation | Any difference between a provider's report and the books |
| Backups | No successful backup for `BackupMaxAgeHours` (off until set) |

### The reviewer console

`/review` shows on one page the held payments, frozen payments, wallets and payout accounts to review, reconciliation
differences, failed notifications and backup status. Backlog item E4 asks who looks at it each morning.

### Logs

The API writes structured logs through .NET's logger (about 40 named events, such as a risk decline or a failed
capture, each with the order or attempt ID). In containers they go to standard output and are lost when a container is
replaced.

### Health

`/health` answers `Healthy` while the process runs. It does not check the database (security review, item S3).

## What is missing

| # | Missing | Why it matters |
|---|---|---|
| M1 | **An outside uptime check.** | If the whole server stops, the gateway cannot email anyone about it. |
| M2 | **A health check that includes the database.** | An uptime check on `/health` today would say all is well while nothing can be saved. |
| M3 | **Metrics.** | Payments per minute, decline rate, time per step and webhook backlog are invisible. A rise in declines or a slow partner shows up only when a merchant complains. |
| M4 | **Logs kept somewhere searchable.** | Investigating an incident (backlog A6) needs the logs from the time it happened, kept for the retention period (C3). |
| M5 | **Alerts that reach a phone out of hours.** | Email alone is easy to miss at night; backlog E3 asks for two people and an escalation path. |
| M6 | **Certificate expiry.** | Caddy renews certificates by itself, but nothing tells a person if renewal keeps failing; the uptime check in step 2 should also warn when the certificate has under 14 days left. |

## What to add, in order

1. **Database health check** (M2). Add a PostgreSQL check, and split `/health/live` from `/health/ready`, so the proxy
   and the uptime check use `ready`. Small code change.
2. **Outside uptime check** (M1). A hosted checker (for example UptimeRobot, Better Stack or the host's own) calling
   `https://<domain>/health/ready` every minute from outside India and inside it, alerting both people named for E3.
3. **Metrics** (M3). Add OpenTelemetry to the API with the standard ASP.NET Core and Npgsql meters, plus a few of the
   gateway's own:
   - payments started, captured, declined (by decline code) and held, per merchant;
   - time for each step (quote, order, pay, confirm), matching the load test's steps;
   - webhooks waiting to be delivered, and failed deliveries;
   - orders in each state, and the oldest in each waiting state.

   Send them to the host's monitoring or a hosted Prometheus and Grafana, with alerts on: decline rate above its usual
   level, 99th percentile of the pay step above an agreed limit (the load test gives a starting point), any 5xx
   responses, and webhook backlog growing.
4. **Logs** (M4). Ship container logs to the host's log service, in India (C5), kept for the period the lawyer and
   accountant set (C3). Check that no log line carries a card number, account number or full name before turning it on.
5. **Out-of-hours alerts** (M5). Send urgent alerts (stuck payments, reconciliation differences, the uptime check) to
   a paging app as well as email, for the two people named under E3.
6. **A written runbook.** For each alert: what it means, what to check first, and who to call. This is the start of the
   incident process (A6).

## What this does not cover

Fraud monitoring beyond the current risk rules, and the suspicious-transaction process (B3), are compliance work, not
monitoring, and stay in the compliance backlog.
