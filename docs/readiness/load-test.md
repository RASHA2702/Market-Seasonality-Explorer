# Load test (milestone M7)

How many payments the gateway handles at once, how long each step takes, and where it slows down. Run on 2026-12-20
against the sandbox, at commit `2b5b7d5`.

## The short answer

On one small machine, with PostgreSQL, the gateway completed **45 whole payments a second** with 16 merchants paying at
once, and none failed. That is about 160,000 payments an hour, far more than a first merchant needs. The slowest step is
the customer's payment (median 260 ms, 99th percentile 386 ms at that load). Every other step stays under 70 ms at the
99th percentile.

These figures come from one shared machine and one shared test payment address, so they show the order of size and the
slowest step, not what production hardware would reach. The test to repeat before launch is at the end.

## What the test does

`deploy/loadtest/load_test.py` drives the merchant API the way a merchant's server would. Each worker is its own
merchant, with its own API key and settlement wallet. In a loop it:

1. asks for a quote (₹5,000 into USDC on Ethereum),
2. creates an order for the verified test customer,
3. pays it through the sandbox (the same path a customer's UPI payment takes, with the test UPI address that is
   always approved),
4. confirms the crypto transfer,
5. reads the order back and counts it when it shows `Completed`.

It reports, for each step, the calls made, the failures and their reasons, and the median, 95th percentile, 99th
percentile and slowest time. A worker stops after 50 failed payments in a row, so a broken setup ends quickly. The script
uses only Python's standard library and refuses any address but localhost unless `--allow-remote` is given.

## The setup

| | |
|---|---|
| Machine | One cloud machine, 4 virtual CPUs, 16 GB memory. The API, the database and the load test all ran on it. |
| API | Release build, `ASPNETCORE_ENVIRONMENT=Production`, no proxy in front. |
| Database | PostgreSQL 17.6 in Docker, default settings, migrations applied by the API at startup. |
| Merchants | 16 throwaway sandbox API keys, made for the test and never committed. |

The gateway's limits are set for real merchants, so a load test passes them within seconds. For the test they were
raised through environment variables. **Never use these values outside a load test.**

```bash
export ASPNETCORE_ENVIRONMENT=Production
export ASPNETCORE_URLS=http://127.0.0.1:5080
export Gateway__Settlement__CoolingOffHours=0
export Gateway__Compliance__FullKycDailyLimit=100000000
export Gateway__Compliance__FullKycMonthlyLimit=1000000000
export Gateway__Risk__MerchantDailyLimit=100000000
export Gateway__Risk__VerifiedMerchantDailyLimit=100000000
export Gateway__Risk__MaxTriesPerMerchant=100000      # the highest the settings allow
export Gateway__Risk__MaxTriesPerInstrument=10000     # the highest the settings allow
export Gateway__Risk__InstrumentWindowMinutes=1
# One client per key, as in the README ("API keys"):
export Gateway__ApiKeys__Clients__0__ClientId=load-0
export Gateway__ApiKeys__Clients__0__KeySha256=<sha256 of key 0>
# ... and so on for each key.
# For PostgreSQL, also:
export Gateway__Storage__Provider=Postgres
export ConnectionStrings__Gateway="Host=127.0.0.1;Port=5432;Username=...;Password=...;Database=..."
```

Then:

```bash
dotnet run --project src/FiatCryptoGateway.Api -c Release
python3 deploy/loadtest/load_test.py --keys keys.txt --duration 40 --json results.json
```

## Results

### PostgreSQL

| Merchants at once | Seconds | Payments | Per second | Failed |
|---|---|---|---|---|
| 4 | 30 | 942 | 31 | 0 |
| 16 | 40 | 1,815 | 45 | 0 |

Time per step in milliseconds (median / 95th percentile / 99th percentile):

| Step | 4 merchants | 16 merchants |
|---|---|---|
| Quote | 2.3 / 4.0 / 5.3 | 6.1 / 11.6 / 17.9 |
| Create order | 14.3 / 20.4 / 23.9 | 38.8 / 53.7 / 67.0 |
| Pay | 90.2 / 116.3 / 132.7 | 259.8 / 319.6 / 385.7 |
| Confirm crypto | 12.1 / 17.3 / 19.7 | 32.6 / 46.9 / 52.4 |
| Read order | 3.8 / 6.5 / 8.2 | 9.1 / 15.9 / 19.5 |

Four times the merchants gave about 1.4 times the payments, and every step got slower. With the API, the database and
the load test sharing 4 CPUs, the machine itself is the limit at 16 merchants.

### In memory (development only)

With storage in memory, 4 merchants reached 294 payments a second for 15 seconds, but 16 merchants over 40 seconds
fell to 121 a second, with slow outliers up to 1.9 s. The in-memory stores slow down as they fill, which is fine for
development and one more reason it must never hold real payments.

## What the test found

1. **The payment step is the slowest, about four times any other.** It judges the risk rules, records the attempt and
   asks the payment network, holding the merchant's lock while it judges and saves. It is the first place to look if
   a merchant's volume ever needs more.
2. **All workers paid with the one test UPI address.** The risk rule that counts tries per payment instrument
   therefore counted every payment in the test against one address. It worked as designed: with the per-instrument
   window at 60 minutes, the first in-memory run stopped at exactly 10,000 payments (the highest limit the settings
   allow), and every later attempt was declined. This also means the pay step's times above include counting a very
   busy instrument, which real customers, each with their own card or UPI address, never are.
3. **A declined attempt answers 200, with the order still `AwaitingFiatPayment`.** This is by design (the customer
   can try again), and the load test now counts it as a failure. Merchants must read the order's status, not the HTTP
   code, to know whether a customer paid. The merchant documentation should say so plainly.
4. **No errors, timeouts or lost payments** in any run against PostgreSQL.

## The test to run before launch

- On the hosting chosen for launch (backlog item C6), with the API and the database on their own machines, behind the
  Caddy proxy, and the load test on a third machine (`--allow-remote`, pointed at your own sandbox only).
- With a set of test UPI addresses and cards, one per worker, so the per-instrument rule sees what it would in real
  use. The sandbox has one always-approved UPI address today; adding more is a small change to
  `SandboxTestInstruments`.
- For at least 30 minutes, so background work (sweeps, alerts, reconciliation, webhooks) runs alongside the payments.
- With a target agreed first, such as the first merchant's expected peak times ten, and the 99th percentile of each
  step under a limit you set.
