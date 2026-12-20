#!/usr/bin/env python3
"""Load test for the sandbox gateway (milestone M7).

Drives the merchant API the way a merchant's server would: each worker, as its own merchant, asks for a quote, creates an
order, pays it through the sandbox and confirms the crypto, then reads the order back. It runs for a fixed time and
reports, for each step, how many calls were made, how many failed and how long they took (median, 95th and 99th
percentile, slowest), and how many whole payments went through per second.

It uses only Python's standard library, talks only to the address it is given, and refuses any address other than
localhost unless --allow-remote is passed, so it is never pointed at someone else's server by mistake. The gateway
itself refuses to run outside the sandbox, so no real money can move.

Usage (see docs/readiness/load-test.md for starting the API with the settings this needs):
    python3 deploy/loadtest/load_test.py --base-url http://127.0.0.1:5080 --keys keys.txt --duration 60
where keys.txt holds one merchant API key per line; one worker runs per key.
"""

import argparse
import json
import statistics
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

STEPS = ["quote", "order", "pay", "confirm", "read"]


class Recorder:
    def __init__(self):
        self._lock = threading.Lock()
        self.latencies = {step: [] for step in STEPS}
        self.failures = {step: {} for step in STEPS}
        self.completed = 0

    def ok(self, step, seconds):
        with self._lock:
            self.latencies[step].append(seconds)

    def fail(self, step, seconds, reason):
        """Counts a failure. seconds is None when no extra call was made, such as a declined attempt."""
        with self._lock:
            if seconds is not None:
                self.latencies[step].append(seconds)
            self.failures[step][reason] = self.failures[step].get(reason, 0) + 1

    def payment_done(self):
        with self._lock:
            self.completed += 1


def call(base, key, method, path, body=None, idempotent=False, timeout=30):
    data = None if body is None else json.dumps(body).encode("utf-8")
    request = urllib.request.Request(base + path, data=data, method=method)
    request.add_header("Authorization", "Bearer " + key)
    if data is not None:
        request.add_header("Content-Type", "application/json")
    if idempotent:
        request.add_header("Idempotency-Key", str(uuid.uuid4()))
    start = time.perf_counter()
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            payload = response.read()
            return response.status, json.loads(payload) if payload else None, time.perf_counter() - start
    except urllib.error.HTTPError as error:
        payload = error.read()
        try:
            code = json.loads(payload).get("error", {}).get("code") or str(error.code)
        except (ValueError, AttributeError):
            code = str(error.code)
        return error.code, {"_error": code}, time.perf_counter() - start


def step(recorder, name, result, expected):
    status, body, seconds = result
    if status in expected:
        recorder.ok(name, seconds)
        return body
    reason = (body or {}).get("_error", str(status)) if isinstance(body, dict) else str(status)
    recorder.fail(name, seconds, f"{status} {reason}")
    return None


def worker(base, key, amount, asset, wallet, deadline, recorder):
    status, _, _ = call(base, key, "POST", "/v1/settlement/wallets", {"network": "ethereum", "address": wallet})
    if status not in (200, 201, 409):
        recorder.fail("quote", None, f"wallet registration {status}")
        return

    failures_in_a_row = 0
    while time.monotonic() < deadline:
        if failures_in_a_row >= 50:
            recorder.fail("quote", None, "worker stopped after 50 failed payments in a row")
            return
        failures_in_a_row += 1
        quote = step(recorder, "quote", call(base, key, "POST", "/v1/quotes",
                                             {"sourceCurrency": "INR", "sourceAmount": amount, "destinationAsset": asset}), (200, 201))
        if quote is None:
            continue
        order = step(recorder, "order", call(base, key, "POST", "/v1/orders",
                                             {"quoteId": quote["quoteId"], "customerId": "cust_verified"}, idempotent=True), (200, 201))
        if order is None:
            continue
        order_id = order["orderId"]
        paid = step(recorder, "pay", call(base, key, "POST", f"/v1/sandbox/orders/{order_id}/pay"), (200,))
        if paid is None:
            continue
        if paid.get("status") == "AwaitingFiatPayment":
            # The gateway answers 200 when its risk rules decline the attempt, and the order waits for another try.
            recorder.fail("pay", None, "attempt declined, order still awaiting payment")
            continue
        if step(recorder, "confirm", call(base, key, "POST", f"/v1/sandbox/orders/{order_id}/confirm"), (200,)) is None:
            continue
        read = step(recorder, "read", call(base, key, "GET", f"/v1/orders/{order_id}"), (200,))
        if read is not None and read.get("status") == "Completed":
            recorder.payment_done()
            failures_in_a_row = 0


def percentile(values, share):
    if not values:
        return None
    ordered = sorted(values)
    index = min(len(ordered) - 1, max(0, int(round(share * len(ordered) + 0.5)) - 1))
    return ordered[index]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base-url", default="http://127.0.0.1:5080")
    parser.add_argument("--keys", required=True, help="file with one merchant API key per line; one worker per key")
    parser.add_argument("--duration", type=float, default=60.0, help="seconds to run")
    parser.add_argument("--amount", default="5000.00", help="rupees per order (the sandbox minimum is about 10 US dollars)")
    parser.add_argument("--asset", default="USDC@ethereum")
    parser.add_argument("--json", help="also write the results to this file")
    parser.add_argument("--allow-remote", action="store_true", help="allow an address other than localhost")
    args = parser.parse_args()

    host = urllib.parse.urlparse(args.base_url).hostname
    if host not in ("127.0.0.1", "localhost", "::1") and not args.allow_remote:
        sys.exit(f"Refusing to load-test {host}: pass --allow-remote only for a sandbox server you run yourself.")

    with open(args.keys, encoding="utf-8") as handle:
        keys = [line.strip() for line in handle if line.strip()]
    if not keys:
        sys.exit("No API keys in the keys file.")

    recorder = Recorder()
    started = time.monotonic()
    deadline = started + args.duration
    threads = []
    for index, key in enumerate(keys):
        wallet = "0x" + format(index + 1, "040x")
        thread = threading.Thread(target=worker, args=(args.base_url.rstrip("/"), key, args.amount, args.asset, wallet, deadline, recorder))
        thread.start()
        threads.append(thread)
    for thread in threads:
        thread.join()
    elapsed = time.monotonic() - started

    results = {"workers": len(keys), "seconds": round(elapsed, 1), "payments_completed": recorder.completed,
               "payments_per_second": round(recorder.completed / elapsed, 2), "steps": {}}
    print(f"{len(keys)} workers for {elapsed:.0f} s: {recorder.completed} payments completed, "
          f"{recorder.completed / elapsed:.2f} per second")
    print(f"{'step':<8} {'calls':>7} {'failed':>7} {'median ms':>10} {'p95 ms':>8} {'p99 ms':>8} {'max ms':>8}")
    for name in STEPS:
        values = recorder.latencies[name]
        failed = sum(recorder.failures[name].values())
        row = {"calls": len(values), "failed": failed, "failures": recorder.failures[name]}
        if values:
            row.update({"median_ms": round(statistics.median(values) * 1000, 1), "p95_ms": round(percentile(values, 0.95) * 1000, 1),
                        "p99_ms": round(percentile(values, 0.99) * 1000, 1), "max_ms": round(max(values) * 1000, 1)})
            print(f"{name:<8} {len(values):>7} {failed:>7} {row['median_ms']:>10} {row['p95_ms']:>8} {row['p99_ms']:>8} {row['max_ms']:>8}")
        results["steps"][name] = row
        for reason, count in sorted(recorder.failures[name].items()):
            print(f"         {count} x {reason}")
    if args.json:
        with open(args.json, "w", encoding="utf-8") as handle:
            json.dump(results, handle, indent=2)


if __name__ == "__main__":
    main()
