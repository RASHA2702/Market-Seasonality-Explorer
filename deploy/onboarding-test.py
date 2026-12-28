#!/usr/bin/env python3
"""Takes on a new merchant on a running container stack, from the outside, as the people do it who are part of it.

CI runs it on every push, in three steps. FILE keeps the throwaway sign-ins from one step to the next.

  onboarding-test.py make-reviewer FILE        Before the stack starts: makes a reviewer's sign-in with the setup command (README,
                                               "Reviewer console") and puts its settings in gateway.env. This needs the .NET SDK.
  onboarding-test.py take-on FILE              Staff open an account and make the link. The merchant sets up its sign-in with it, sends its
                                               business, and adds a wallet and an API key. Staff activate it, its server asks for a payment,
                                               and a customer pays it. Everything goes through the HTTPS proxy, and nothing is restarted.
  onboarding-test.py still-there FILE ADDRESS  Checks that this merchant can sign in, sees its payment and can use its key at another gateway,
                                               such as one that runs on a restored backup (deploy/backup/test-backup.sh).

It needs Python 3 and Docker, and the stack running with a local certificate (GATEWAY_TLS=internal, the default). It leaves a merchant
behind, and the gateway never deletes one: use it on a stack that is thrown away afterwards.
"""
import base64
import hmac
import http.client
import json
import os
import pathlib
import re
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
WALLET = "0x2222222222222222222222222222222222222222"
NAME = "Acme Books"


def failed(why):
    sys.exit(f"FAILED: {why}")


def passed(what):
    print(f"ok: {what}", flush=True)


def check(holds, why):
    if not holds:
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
        if method == "POST" and path == "/v1/orders":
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

    def api(self, method, path, body=None, token=None):
        status, _, text = self.ask(method, path, body, token)
        check(200 <= status < 300, f"{method} {path} answered {status}: {text[:300]}")
        return json.loads(text) if text else None

    def refusal(self, method, path, body=None, token=None):
        status, _, text = self.ask(method, path, body, token)
        check(400 <= status < 500, f"{method} {path} should have been refused, and answered {status}")
        return json.loads(text)["error"]["code"]


def save(file, kept):
    file.parent.mkdir(parents=True, exist_ok=True)
    with os.fdopen(os.open(file, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w", encoding="utf-8") as out:
        json.dump(kept, out)


def make_reviewer(file):
    password = secrets.token_urlsafe(24)
    setup = subprocess.Popen(
        ["dotnet", "run", "--project", "src/FiatCryptoGateway.ReviewerSetup", "--", "--no-colour"],
        cwd=ROOT, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8")
    setup.stdin.write(f"onboarding-test\nOnboarding test\n{password}\n{password}\n")
    setup.stdin.flush()
    said = ""
    while not said.endswith("Enter the 6-digit code the app shows now: "):
        more = setup.stdout.read(1)
        check(more, "the reviewer setup command stopped before it asked for a code")
        said += more
    key = re.search(r"enter this key by hand[^:]*: ([A-Z2-7 ]+)", said)[1].replace(" ", "")
    said, _ = setup.communicate(Authenticator(key).code() + "\n")
    settings = re.findall(r"^export (Gateway__Review__Reviewers__0__\w+=.+)$", said, re.MULTILINE)
    check(setup.returncode == 0 and len(settings) == 4, "the reviewer setup command did not print the four settings")
    with open(ROOT / "gateway.env", "a", encoding="utf-8") as out:
        out.write("\n".join(settings) + "\n")
    save(file, {"reviewer": {"username": "onboarding-test", "password": password, "key": key}})
    passed("made a reviewer's sign-in with the setup command, and put its settings in gateway.env")


def take_on(file):
    kept = json.loads(file.read_text(encoding="utf-8"))
    with tempfile.TemporaryDirectory() as folder:
        command(*COMPOSE, "cp", "proxy:/data/caddy/pki/authorities/local/root.crt", f"{folder}/root.crt")
        gateway = Gateway(f"https://{DOMAIN}:{PORT}", f"{folder}/root.crt")
    container = command(*COMPOSE, "ps", "--quiet", "api").strip()
    started = command("docker", "inspect", "--format", "{{.State.StartedAt}}", container)
    why = {"reason": "Onboarding test."}

    # Staff open the account, and make the link for the merchant.
    reviewer = kept["reviewer"]
    phone = Authenticator(reviewer["key"], reviewer.get("lastStep", 0))
    staff = gateway.api("POST", "/v1/review/sign-in", {
        "username": reviewer["username"], "password": reviewer["password"], "code": phone.code()})["token"]
    reviewer["lastStep"] = phone.last_step
    save(file, kept)
    merchant_id = f"acme-books-{secrets.token_hex(3)}"
    account = f"/v1/review/merchants/{merchant_id}"
    opened = gateway.api("POST", "/v1/review/merchants", {"clientId": merchant_id, "name": NAME} | why, staff)
    check(opened["status"] == "Onboarding", f"the new account is {opened['status']}")
    link = gateway.api("POST", f"{account}/invitation", why, staff)["link"]
    page, invitation = link.split("#invitation=")
    check(page == f"https://{DOMAIN}/merchant", f"the link leads to {page}")
    passed(f"staff opened the account of {merchant_id} and made its sign-in link")

    # The merchant sets up its sign-in with it, once.
    status, _, text = gateway.ask("GET", "/merchant")
    check(status == 200 and 'id="set-up-form"' in text, f"the merchants' page answered {status}, without the form to set up a sign-in")
    invited = gateway.api("POST", "/v1/account/invitation", {"invitation": invitation})
    check((invited["clientId"], invited["name"]) == (merchant_id, NAME), "the link is for another merchant")
    password, app = secrets.token_urlsafe(24), Authenticator(invited["authenticatorKey"])
    accept = {"invitation": invitation, "password": password, "authenticatorKey": app.key, "code": app.code()}
    merchant = gateway.api("POST", "/v1/account/invitation/accept", accept)["token"]
    again = gateway.refusal("POST", "/v1/account/invitation", {"invitation": invitation})
    check(again == "INVITATION_NOT_VALID", f"a link that was used is refused with {again}")
    passed("the merchant set up its password and its authenticator app, and the link works no more")

    # It sends its business and adds what it needs. Until then, and until staff say so, it takes no payments.
    ten_thousand = {"sourceCurrency": "INR", "sourceAmount": "10000.00", "destinationAsset": "USDC@ethereum"}
    key = gateway.api("POST", "/v1/account/keys", {"label": "Shop server"}, merchant)["apiKey"]
    too_early = gateway.refusal("POST", f"{account}/activate", why, staff)
    check(too_early == "BUSINESS_NOT_VERIFIED", f"an account without a verified business is not activated because of {too_early}")
    business = gateway.api("POST", "/v1/account/business", {"registrationNumber": "TESTBIZ0001"}, merchant)
    check(business["status"] == "Verified", f"the business is {business['status']}")
    wallet = gateway.api("POST", "/v1/account/settlement/wallets", {"network": "ethereum", "address": WALLET}, merchant)
    check(wallet["status"] == "Active", f"the wallet is {wallet['status']} (is Gateway__Settlement__CoolingOffHours=0?)")
    refused = gateway.refusal("POST", "/v1/quotes", ten_thousand, key)
    check(refused == "MERCHANT_NOT_ACTIVE", f"a payment before the account is active is refused with {refused}")
    activated = gateway.api("POST", f"{account}/activate", why, staff)
    check(activated["status"] == "Active", f"the activated account is {activated['status']}")
    passed("its business was verified, it added a wallet and an API key, and it could take payments only once staff had activated it")

    # Its server asks for a payment, and a customer pays it on the hosted page.
    quote = gateway.api("POST", "/v1/quotes", ten_thousand, key)["quoteId"]
    order = gateway.api("POST", "/v1/orders", {"quoteId": quote, "customerId": "cust_verified"}, key)
    checkout = order["checkoutUrl"]
    path = urlsplit(checkout).path
    status, _, text = gateway.ask("GET", path)
    check(status == 200 and NAME in text and "₹10,000.00" in text, f"the customer's page answered {status}, without the merchant or the amount")
    card = {"method": "card", "card_number": "4111 1111 1111 1111", "card_expiry": time.strftime("12/") + str(time.gmtime().tm_year + 2)[2:], "card_code": "737"}
    status, onward, _ = gateway.ask("POST", f"{path}/pay", form=card)
    check(onward == checkout, f"the page answered the payment with {status}, and did not lead back to itself")
    check("Payment received" in gateway.ask("GET", path)[2], "the customer's page does not show the payment as received")
    status = ""
    for _ in range(60):
        status = gateway.api("GET", f"/v1/orders/{order['orderId']}", token=key)["status"]
        if status == "Completed":
            break
        if status == "CryptoSent":
            gateway.ask("POST", f"/v1/sandbox/orders/{order['orderId']}/confirm", token=key)
        time.sleep(1)
    check(status == "Completed", f"the payment did not complete (it is {status})")
    passed(f"a customer paid its first payment, {order['orderId']}")

    # The merchant and staff see what has happened, and the gateway has kept what is secret out of its logs.
    kept["merchant"] = {
        "clientId": merchant_id, "password": password, "authenticatorKey": app.key, "lastStep": app.last_step, "apiKey": key, "orderId": order["orderId"]}
    see_payment(gateway, merchant, kept["merchant"])
    history = [action["action"] for action in gateway.api("GET", account, token=staff)["history"]]
    check(history == ["Opened", "Invited", "SignInSet", "KeyCreated", "BusinessSent", "Activated"], f"the account's history is {history}")
    check(started == command("docker", "inspect", "--format", "{{.State.StartedAt}}", container), "the API was restarted in the meantime")
    passed("the merchant sees the payment, staff see who did what, and the gateway ran all the time")
    logs = command(*COMPOSE, "logs", "--no-color")
    for name, secret in {
        "link": invitation, "password": password, "authenticator key": app.key, "API key": key, "session": merchant, "customer's payment link": path.rsplit("/", 1)[1],
        "reviewer's password": reviewer["password"], "reviewer's session": staff,
    }.items():
        check(secret not in logs, f"the containers wrote the {name} to their logs")
    check("/v1/account/invitation/accept" in logs and "/checkout/[hidden]/pay" in logs, "the containers' logs do not show what was asked for")
    passed("no password, key, link or session is in the containers' logs")
    save(file, kept)


def see_payment(gateway, token, merchant):
    payments = gateway.api("GET", "/v1/account/payments", token=token)["payments"]
    check([payment["paymentId"] for payment in payments] == [merchant["orderId"]], f"the merchant's page lists {len(payments)} payments, or another one")
    seen = (payments[0]["status"], payments[0]["price"])
    check(seen == ("Completed", {"asset": "INR", "amount": "10000.00"}), f"the merchant's page shows the payment as {seen}")


def still_there(file, address):
    merchant = json.loads(file.read_text(encoding="utf-8"))["merchant"]
    gateway = Gateway(address)
    signed_in = gateway.api("POST", "/v1/account/sign-in", {
        "clientId": merchant["clientId"], "password": merchant["password"],
        "code": Authenticator(merchant["authenticatorKey"], merchant["lastStep"]).code()})
    check(signed_in["merchant"] == {"clientId": merchant["clientId"], "name": NAME}, f"it was signed in as {signed_in['merchant']}")
    see_payment(gateway, signed_in["token"], merchant)
    status = gateway.api("GET", f"/v1/orders/{merchant['orderId']}", token=merchant["apiKey"])["status"]
    check(status == "Completed", f"its server finds the payment as {status}")
    passed(f"{merchant['clientId']} signs in there with the same password and authenticator app, sees its payment, and its API key works")


def main(action="", file="", *more):
    actions = {("make-reviewer", 0): make_reviewer, ("take-on", 0): take_on, ("still-there", 1): still_there}
    chosen = actions.get((action, len(more)))
    if not chosen or not file:
        sys.exit(__doc__)
    chosen(pathlib.Path(file).resolve(), *more)


main(*sys.argv[1:])
