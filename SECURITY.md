# Security policy

## Safety boundary

This build is sandbox-only. Every provider is simulated, and the API validates at startup that
`Gateway:Mode` is `Sandbox` and `Gateway:AllowRealFundsMovement` is `false`; anything else stops the
process. Connecting real money requires new, separately reviewed provider adapters, licences and an
explicit change to this policy.

## Secrets

- Never commit API keys, webhook secrets, provider credentials, private keys, wallet seeds or `.env` files.
  CI runs a secret scan on every push and pull request.
- API keys are stored only as SHA-256 hashes. For a merchant in the settings (`Gateway:ApiKeys`) they are compared in
  constant time: issue a separate key per client and rotate by adding the new hash before removing the old one. A
  merchant the gateway keeps makes and revokes its own keys, which staff never see.
- `Gateway:Secrets:Key` encrypts what the gateway must read back for the merchants it keeps: their authenticator keys
  and webhook secrets. Whoever has it and a copy of the database can make a merchant's codes and sign notifications in
  the gateway's name, so keep it in a secret store, apart from the database and its backups, and keep a second copy in a
  safe place. If it may have leaked, replace it (README, "Merchant accounts"), and if the database may have leaked with
  it, give every merchant a new sign-in link and have it replace its webhook secret.
- The same key guards the PINs of people with a wallet. There are only a million PINs, so whoever has it and a copy of
  the database can find out every one. To pay with one they still need a phone that is remembered, or the password and
  the code from the mail.
- A merchant's sign-in link is as good as its account until it is used. Send it where only the merchant reads it, and
  cancel it on the console if it went astray.
- Reviewers sign in with their own account: a password (stored only as a PBKDF2 hash) and an authenticator-app
  code. API keys cannot have the reviewer role. A reviewer's authenticator key (`TotpSecret`) is a secret like any
  other: keep it in a secret store, and if it may have leaked, create new settings with the reviewer setup command.
  Never share a reviewer account. In production, consider making `/review` and `/v1/review` reachable only from an
  internal network or a VPN.
- Webhook secrets come from configuration, or are made by the gateway for a merchant that sets its own webhook and
  shown to it once. Signatures are verified over the raw body before parsing, with
  a 5-minute replay window; several signatures may be active during rotation.
- In any deployed environment, keep secrets in a managed secret store, not in files.

## Running it

- Run the API only behind the HTTPS proxy (`docker compose --profile gateway`), never published directly. Set
  `Gateway:Proxy:TrustedNetworks` to the proxy's address only; never to a whole public range or `0.0.0.0/0` (startup
  refuses that).
- Keep `/review` and `/v1/review` limited to your office or VPN networks with `GATEWAY_REVIEW_FROM`. Merchants sign in
  at `/merchant`, which is open to the internet.
- Only the published test businesses can be checked (`TESTBIZ0001` to `TESTBIZ0008`). The gateway refuses any other number before it goes
  anywhere and does not log it, but do not enter a real registration number: it may belong to a person.
- Never set `Gateway:MerchantSettings:AllowLocalUrls` on a server: merchants could then make the gateway call what only it
  can reach. The API refuses to start with it when `Gateway:Checkout:BaseUrl` is not the machine it runs on.
- Raise the pinned image versions (Dockerfile, docker-compose.yml) regularly to pick up security fixes, and rebuild.
- Delete the proxy's logs from before 25 December 2026. They can hold customers' payment links, and whoever has a link can see
  that order and pay it. Since then no log holds one.
- Keep `.env` and `gateway.env` out of version control (both are ignored); on a server, use the platform's secret
  store instead.
- The alert mail password (`Gateway:Alerts:Smtp:Password`) is a secret: keep it in `gateway.env` or a secret store.
  Alert emails carry no customer details; keep it that way if you add checks.
- Backups are encrypted to `BACKUP_AGE_RECIPIENTS`. Keep the private backup key off the server (password manager and
  a printed copy in a safe place). If it may have leaked, make a new key pair, switch the recipients, and treat older
  backups as readable by whoever has the old key. Practise a restore regularly; a backup never restored is not
  known to work.

## Data

- Store references to KYC results, not identity documents; those stay with the KYC provider.
- Do not log full request bodies, API keys, signatures, wallet seeds or personal data.
- Sanctions and wallet-screening findings are never returned to API clients in detail (`ORDER_NOT_PERMITTED`),
  to avoid tipping off a customer under suspicion.

## Money integrity

- The ledger and order history are append-only, enforced by database triggers; corrections are reversing
  entries. The production database user should additionally be denied UPDATE, DELETE and TRUNCATE on
  history tables.
- Provider calls that move value (buy, send, refund) must be idempotent per order ID.

## Reporting a vulnerability

Do not open a public issue for a vulnerability or include secrets in one. Report it privately to the
repository owner, rotate any credential that may be exposed, and keep only redacted evidence.
