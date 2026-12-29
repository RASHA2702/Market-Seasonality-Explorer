"""What the checks of a running container stack have in common: onboarding-test.py and wallet-test.py.

They ask from the outside, as people and their programs do. They need Python 3 and Docker, and the stack running with a local certificate
(GATEWAY_TLS=internal, the default). FILE keeps the throwaway sign-ins from one step to the next.
"""
import base64
import hmac
import http.client
import json
import os
import pathlib
import secrets
import socket
import ssl
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlencode, urlsplit

ROOT = pathlib.Path(__file__).resolve().parent.parent
DOMAIN = os.environ.get("GATEWAY_DOMAIN", "localhost")
PORT = int(os.environ.get("GATEWAY_HTTPS_PORT", "443"))
COMPOSE = ["docker", "compose", "--profile", "gateway"]
MADE_ONCE = ("/v1/orders", "/v1/sandbox/wallet/money", "/v1/sandbox/wallet/payments")


def failed(why):
    sys.exit(f"FAILED: {why}")


def passed(what):
    print(f"ok: {what}", flush=True)


def check(holds, why):
    if not holds:
        failed(why)


def soon(holds, why):
    """Waits until this holds, for half a minute at most."""
    for _ in range(30):
        if holds():
            return
        time.sleep(1)
    failed(why)


def command(*words):
    done = subprocess.run(words, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", check=False)
    check(done.returncode == 0, f"{' '.join(words)}: {done.stderr.strip()[-600:]}")
    return done.stdout + done.stderr


class Authenticator:
    """An authenticator app. The gateway takes each code once, so the next one is waited for when the last was only just used."""

    def __init__(self, key, last_step=0):
        self.key, self.last_step = key, last_step

    def code(self):
        while int(time.time()) // 30 <= self.last_step:
            time.sleep(1)
        self.last_step = int(time.time()) // 30
        key = base64.b32decode(self.key + "=" * (-len(self.key) % 8))
        digest = hmac.new(key, self.last_step.to_bytes(8, "big"), "sha1").digest()
        start = digest[-1] & 15
        return f"{(int.from_bytes(digest[start:start + 4], 'big') & 0x7FFFFFFF) % 1_000_000:06}"


class Gateway:
    """Asks a gateway on this machine, whatever name it goes by. Over HTTPS it trusts only the certificate authority it is given."""

    def __init__(self, address, authority=None):
        self.address = urlsplit(address)
        self.port = self.address.port or (443 if authority else 80)
        self.tls = ssl.create_default_context(cafile=authority) if authority else None

    def ask(self, method, path, body=None, token=None, form=None):
        """Returns the status, the address it sends a browser on to, and the text of the answer."""
        headers = {"Accept": "application/json"} | ({"Authorization": f"Bearer {token}"} if token else {})
        data = None
        if body is not None:
            data, headers["Content-Type"] = json.dumps(body), "application/json"
        elif form is not None:
            data, headers["Content-Type"] = urlencode(form), "application/x-www-form-urlencoded"
        if method == "POST" and path in MADE_ONCE:
            headers["Idempotency-Key"] = secrets.token_hex(16)
        connection = http.client.HTTPConnection(self.address.hostname, self.port, timeout=60)
        connection.sock = socket.create_connection(("127.0.0.1", self.port), timeout=60)
        if self.tls:
            connection.sock = self.tls.wrap_socket(connection.sock, server_hostname=self.address.hostname)
        try:
            connection.request(method, path, data, headers)
            answer = connection.getresponse()
            return answer.status, answer.headers.get("Location"), answer.read().decode()
        finally:
            connection.close()

    def answers(self):
        try:
            return self.ask("GET", "/health")[0] == 200
        except OSError:
            return False

    def api(self, method, path, body=None, token=None):
        status, _, text = self.ask(method, path, body, token)
        check(200 <= status < 300, f"{method} {path} answered {status}: {text[:300]}")
        return json.loads(text) if text else None

    def refusal(self, method, path, body=None, token=None):
        status, _, text = self.ask(method, path, body, token)
        check(400 <= status < 500, f"{method} {path} should have been refused, and answered {status}")
        return json.loads(text)["error"]["code"]


def public_gateway():
    """The gateway where everybody finds it, behind its HTTPS proxy. Right after the stack starts, the proxy may still be making its certificate."""
    with tempfile.TemporaryDirectory() as folder:
        authority = f"{folder}/root.crt"
        fetch = [*COMPOSE, "cp", "proxy:/data/caddy/pki/authorities/local/root.crt", authority]
        soon(lambda: subprocess.run(fetch, cwd=ROOT, capture_output=True, check=False).returncode == 0,
             "the proxy has no local certificate authority (is GATEWAY_TLS=internal?)")
        gateway = Gateway(f"https://{DOMAIN}:{PORT}", authority)
    soon(gateway.answers, "the gateway does not answer through its proxy")
    return gateway


def load(file):
    return json.loads(file.read_text(encoding="utf-8"))


def save(file, kept):
    file.parent.mkdir(parents=True, exist_ok=True)
    with os.fdopen(os.open(file, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w", encoding="utf-8") as out:
        json.dump(kept, out)


def sign_in_staff(gateway, file, kept):
    """Signs in the reviewer that is kept there, and returns their session."""
    reviewer = kept["reviewer"]
    phone = Authenticator(reviewer["key"], reviewer.get("lastStep", 0))
    session = gateway.api("POST", "/v1/review/sign-in", {
        "username": reviewer["username"], "password": reviewer["password"], "code": phone.code()})["token"]
    reviewer["lastStep"] = phone.last_step
    save(file, kept)
    return session


def check_logs(kept_out, asked_for):
    """What the containers wrote to their logs shows what was asked for, and nothing that is secret."""
    logs = command(*COMPOSE, "logs", "--no-color")
    for name, secret in kept_out.items():
        check(secret not in logs, f"the containers wrote the {name} to their logs")
    for path in asked_for:
        check(path in logs, f"the containers' logs do not show that {path} was asked for")


def run(explained, steps):
    """Runs the step that the command line names, with FILE and as much else as it needs."""
    action, file, *more = [*sys.argv[1:], "", ""][:max(2, len(sys.argv) - 1)]
    chosen = steps.get((action, len(more)))
    if not chosen or not file:
        sys.exit(explained)
    chosen(pathlib.Path(file).resolve(), *more)
