#!/usr/bin/env python3
"""Has somebody made up sign up for a wallet on a running container stack, from the outside, as the app does it.

CI runs it on every push. FILE is the one of onboarding-test.py, which has the reviewer's sign-in in it (its step make-reviewer).

  wallet-test.py sign-up FILE              A person signs up with the code from their mail, and sends a test passport and a test visa. Staff
                                           approve them. Then money is added, and a shop is paid. All of it goes through the HTTPS proxy.
  wallet-test.py still-there FILE ADDRESS  Checks that this person can sign in at another gateway, and finds the same money there, such as at
                                           one that runs on a restored backup (deploy/backup/test-backup.sh).

It needs Python 3 and Docker, and the stack running with a local certificate (GATEWAY_TLS=internal, the default). It leaves a wallet behind,
and the gateway never deletes one: use it on a stack that is thrown away afterwards.
"""
import re
import secrets
import sys

sys.dont_write_bytecode = True  # leaves nothing behind in the project
from stack import Gateway, check, check_logs, load, passed, public_gateway, run, save, sign_in_staff  # noqa: E402

PEOPLE = "/v1/review/wallets/people"
ADD, PAY = "/v1/sandbox/wallet/money", "/v1/sandbox/wallet/payments"


def sign_up(file):
    kept = load(file)
    gateway = public_gateway()
    person = {"email": f"visitor-{secrets.token_hex(6)}@example.com", "password": secrets.token_urlsafe(24)}
    passport = f"TEST{secrets.randbelow(10_000):04}1"

    # A person signs up, which takes the code that was mailed to them. The sandbox mails nothing and hands the mail over.
    sent = gateway.api("POST", "/v1/wallet/sign-up", person)
    wrong = str((int(code_in(sent)) + 1) % 1_000_000).zfill(6)
    refused = gateway.refusal("POST", "/v1/wallet/session", {"ticket": sent["ticket"], "code": wrong})
    check(refused == "CODE_NOT_VALID", f"another code than the one in the mail is refused with {refused}")
    session, wallet = enter(gateway, sent)
    check(wallet["person"]["status"] == "NoPapers" and wallet["person"]["email"] == person["email"], f"the new wallet belongs to {wallet['person']}")
    person["walletId"] = wallet["walletId"]
    passed("somebody signed up with the code from their mail, and has a wallet")

    # They send a passport and a visa. No money moves before staff have approved both.
    papers = gateway.api("POST", "/v1/wallet/papers", {"passportNumber": passport, "visaNumber": "VISA00030"}, session)
    check(papers["status"] == "UnderReview", f"the passport and the visa are {papers['status']}")
    too_early = gateway.refusal("POST", ADD, {"amount": 5000}, session)
    check(too_early == "PAPERS_NOT_APPROVED", f"money before the approval is refused with {too_early}")
    staff = sign_in_staff(gateway, file, kept)
    seen = gateway.api("POST", f"{PEOPLE}/find", {"email": person["email"]}, staff)
    check(seen["walletId"] == person["walletId"], "staff find another person at this address")
    approved = gateway.api("POST", f"{PEOPLE}/{seen['walletId']}/papers/{seen['papers'][-1]['checkId']}/approve", {"reason": "Wallet test."}, staff)
    check(approved["papers"][-1]["status"] == "Approved", f"the approved papers are {approved['papers'][-1]['status']}")
    passed("they sent a passport and a visa, and money could move only once staff had approved both")

    # Money comes in and goes to a shop, and the books say the same as the wallet.
    gateway.api("POST", ADD, {"amount": 5000}, session)
    gateway.api("POST", PAY, {"shop": "Test Tea Stall", "amount": 480.50}, session)
    see_wallet(gateway, session, person)
    books = gateway.api("GET", "/v1/review/ledger/balances", token=staff)["wallets"]
    check(books["addUp"] and books["count"] >= 1, f"staff see that the wallets do not add up: {books}")
    passed("they added money and paid a shop, and the books say what the wallet says")

    check_logs({
        "address": person["email"], "password": person["password"], "ticket": sent["ticket"], "session": session, "passport's number": passport,
        "reviewer's password": kept["reviewer"]["password"], "reviewer's session": staff,
    }, ["/v1/wallet/sign-up", f"{PEOPLE}/find", PAY])
    passed("no address, password, session or passport is in the containers' logs")
    kept["person"] = person
    save(file, kept)


def still_there(file, address):
    person = load(file)["person"]
    gateway = Gateway(address)
    sent = gateway.api("POST", "/v1/wallet/sign-in", {"email": person["email"], "password": person["password"]})
    session, _ = enter(gateway, sent)
    see_wallet(gateway, session, person)
    passed("the person with the wallet signs in there with the same password, is still approved, and finds the same money")


def code_in(sent):
    return re.search("[0-9]{6}", sent["testMail"]["text"])[0]


def enter(gateway, sent):
    """Signs in with the code that was mailed. Returns the session, and the wallet as the app first sees it."""
    signed_in = gateway.api("POST", "/v1/wallet/session", {"ticket": sent["ticket"], "code": code_in(sent)})
    return signed_in["token"], signed_in["wallet"]


def see_wallet(gateway, session, person):
    wallet = gateway.api("GET", "/v1/wallet", token=session)
    seen = (wallet["walletId"], wallet["person"]["status"], wallet["balances"])
    check(seen == (person["walletId"], "Approved", [{"asset": "INR", "amount": "4519.50"}]), f"the app shows the wallet as {seen}")
    moved = [(movement["kind"], movement["amount"]) for movement in gateway.api("GET", "/v1/wallet/movements", token=session)["movements"]]
    check(moved == [("Payment", "480.50"), ("MoneyAdded", "5000.00")], f"the app shows these movements: {moved}")


run(__doc__, {("sign-up", 0): sign_up, ("still-there", 1): still_there})
