# Security review (milestone M7)

A review of the code and its setup on 2026-12-20, at commit `2b5b7d5`, checked again on 2026-12-24 at commit `332d735`
after merchant accounts, merchant sign-in and business checks (M6) were added. It is an engineer's review of the code, not a
penetration test or a certified audit; a partner or regulator will ask for those separately (see the end).

## The short answer

The gateway is built carefully for a sample: keys are stored only as hashes, reviewers sign in with two factors, the
books cannot be edited, the database enforces the same rules as the code, the sandbox cannot move real money, and CI
scans for leaked secrets. Nothing found here is a hole that lets money move wrongly. The gaps are the ones a sample
usually has before launch: no rate limit on the public checkout pages and the merchant API, a health check that does
not look at the database, no metrics, and card fields on the gateway's own pages.

## What is already in place

| Area | What the code does |
|---|---|
| Real money | The API refuses to start outside the sandbox (`SECURITY.md`). There are no live provider settings. |
| Merchant API keys | Stored only as SHA-256 hashes and compared in constant time. A key cannot be given the reviewer role. |
| Reviewers | Each has an account with a password and an authenticator code. Sign-in is rate limited per client address, and every sign-in, failure, pause and sign-out is logged. The console and review API answer only from private networks by default (`GATEWAY_REVIEW_FROM`). |
| Merchant accounts | Merchants now sign in at `/merchant` with their own password. Sign-in is rate limited per client address, and only a few password checks run at once, so a flood of sign-ins cannot crowd out payments. A merchant the gateway keeps takes no payments until a reviewer has checked its business. |
| Checkout links | Signed tokens. A request with a wrong token reveals nothing. Each order allows a fixed number of payment attempts. |
| Card testing | Risk rules limit tries per card or UPI address and per merchant within a window, and hold large payments. |
| Webhooks in | The sandbox provider's events are signature-checked. |
| Books | Append-only ledger, balanced by the database; legal state changes enforced by triggers; one order per quote. |
| Idempotency | Creating orders and payments takes an `Idempotency-Key`, and a repeat with a different body is refused. |
| Proxy | Caddy terminates HTTPS, drops the `Server` header, limits request bodies to 1 MB, and replaces any client-sent `X-Forwarded-For`; the API trusts that header only from the proxy. HSTS is ready to switch on. |
| Checkout pages | Security headers set by the page itself; form bodies have their own size limit. |
| Container | Small image with no shell, running as a non-root user on a read-only file system. |
| Secrets | `.env` is not tracked; CI runs a secret scan (gitleaks) on every push. Backups are encrypted with `age`. |
| Packages | `dotnet list package --vulnerable --include-transitive`: no known vulnerable packages. Warnings are errors, with the recommended analysers on. |

## Gaps, most important first

| # | Gap | Why it matters | What to do | Who |
|---|---|---|---|---|
| S1 | **Card fields on the gateway's own pages** (backlog A2). | Taking card numbers on our own page puts the whole gateway in PCI DSS scope. | Use a certified provider's hosted fields or the licensed partner's checkout. Already a launch blocker. | Engineering, with the partner |
| S2 | **No rate limit on the public checkout pages or per merchant API key.** Only reviewer and merchant sign-in are limited. | The per-order and per-instrument limits stop card testing, but nothing stops one address from flooding the status pages or one merchant key from flooding the API, which slows everyone. | Add ASP.NET Core rate limiting: per client address on `/checkout/*` and `/pay/*`, per API key on `/v1/*`, answering 429. | Engineering |
| S3 | **The health check does not look at the database.** `/health` says Healthy while PostgreSQL is down. | A load balancer or uptime monitor would keep sending traffic to an API that cannot save anything. | Add a database check, and split `/health/live` (the process runs) from `/health/ready` (it can serve). | Engineering |
| S4 | **No metrics.** The gateway logs and emails alerts but publishes no counts or timings. | Nobody can see a slow day or a rising decline rate until something breaks. See [monitoring.md](monitoring.md). | Add OpenTelemetry metrics and traces. | Engineering |
| S5 | **The repository is public.** | Anyone can read the code, the design and the compliance backlog. That is fine for a sample, but it is a decision about your IP, and your employment agreement (Coats, clause 1.7) needs written permission for outside business work. | Decide whether it stays public; get the employer's written permission before any business use. | You |
| S6 | **Dependency updates.** Npgsql 11, MailKit 5 and Microsoft.Extensions 11 are out; the repo uses the versions before them. | No known vulnerabilities today, but staying many versions behind makes security fixes harder to take later. | Turn on Dependabot (or Renovate) for NuGet and GitHub Actions, and take major updates one at a time with the tests. | Engineering |
| S7 | **Secrets in environment variables.** | Fine on one machine; on shared hosting anyone with access to the process list or container settings can read them. | Use the host's secret store (backlog C6) for the database password, link secret, SMTP password and backup key. | You (choose); Engineering |
| S8 | **No third-party test.** | Partners and regulators usually ask for an independent penetration test and, for card data, PCI evidence. | Book a test once the hosting and partner are chosen, and fix what it finds before the first merchant. | You |

## Not reviewed here

- The partner's own systems, which do not exist yet (backlog A1).
- The hosting, network and access to the servers, which are not chosen (backlog C5, C6).
- Load and abuse at scale; see [load-test.md](load-test.md).
