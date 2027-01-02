#!/usr/bin/env python3
"""Has somebody made up sign up for a wallet on a running container stack, from the outside, as the app does it.

CI runs it on every push. FILE is the one of onboarding-test.py, which has the reviewer's sign-in in it (its step make-reviewer).

  wallet-test.py sign-up FILE              A person signs up with the code from their mail, and sends a test passport and a test visa. Staff
                                           approve them. Then a test card pays for money in the wallet, a shop is paid, and what is left goes
                                           back to the card. All of it goes through the HTTPS proxy.
  wallet-test.py still-there FILE ADDRESS  Checks that this person can sign in at another gateway, and finds the same money there, such as at
                                           one that runs on a restored backup (deploy/backup/test-backup.sh).

It needs Python 3 and Docker, and the stack running with a local certificate (GATEWAY_TLS=internal, the default). It leaves a wallet behind,
and the gateway never deletes one: use it on a stack that is thrown away afterwards.
"""
import re
import secrets
import sys
import time

sys.dont_write_bytecode = True  # leaves nothing behind in the project
from stack import Gateway, check, check_logs, load, passed, public_gateway, run, save, sign_in_staff  # noqa: E402

PEOPLE = "/v1/review/wallets/people"
TOP_UPS, SEND_BACKS, PAY = "/v1/wallet/top-ups", "/v1/wallet/send-backs", "/v1/sandbox/wallet/payments"
CARD = {"number": "4000008400000001", "expiryMonth": 12, "expiryYear": time.gmtime().tm_year + 2, "securityCode": "123"}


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
    too_early = gateway.refusal("POST", TOP_UPS, {"amount": 5000, "currency": "USD"}, session)
    check(too_early == "PAPERS_NOT_APPROVED", f"money before the approval is refused with {too_early}")
    staff = sign_in_staff(gateway, file, kept)
    seen = gateway.api("POST", f"{PEOPLE}/find", {"email": person["email"]}, staff)
    check(seen["walletId"] == person["walletId"], "staff find another person at this address")
    approved = gateway.api("POST", f"{PEOPLE}/{seen['walletId']}/papers/{seen['papers'][-1]['checkId']}/approve", {"reason": "Wallet test."}, staff)
    check(approved["papers"][-1]["status"] == "Approved", f"the approved papers are {approved['papers'][-1]['status']}")
    passed("they sent a passport and a visa, and money could move only once staff had approved both")

    # A card pays for money in the wallet. It goes to a shop, and what is left back to the card. The books say the same as the wallet.
    add_by_card(gateway, session, 5000, costs=("100.00", "18.00", "5118.00"))
    gateway.api("POST", PAY, {"shop": "Test Tea Stall", "amount": 480.50}, session)
    left = gateway.api("POST", SEND_BACKS, token=session)
    offered = (left["status"], left["total"]["amount"], [(part["card"], part["returned"]["asset"]) for part in left["parts"]])
    check(offered == ("Offered", "4519.50", [(f"Visa ····{CARD['number'][-4:]}", "USD")]), f"what is left goes back as {offered}")
    returned = gateway.api("POST", f"{SEND_BACKS}/{left['offerId']}/confirm", token=session)["status"]
    check(returned == "Returned", f"the money for the card is {returned}")
    add_by_card(gateway, session, 1000, costs=("20.00", "3.60", "1023.60"))
    see_wallet(gateway, session, person)
    books = gateway.api("GET", "/v1/review/ledger/balances", token=staff)["wallets"]
    check(books["addUp"] and books["count"] >= 1, f"staff see that the wallets do not add up: {books}")
    passed("their card paid for money in the wallet, they paid a shop, what was left went back to the card, and the books say what the wallet says")

    check_logs({
        "address": person["email"], "password": person["password"], "ticket": sent["ticket"], "session": session, "passport's number": passport,
        "card's number": CARD["number"], "reviewer's password": kept["reviewer"]["password"], "reviewer's session": staff,
    }, ["/v1/wallet/sign-up", f"{PEOPLE}/find", TOP_UPS, SEND_BACKS, PAY])
    passed("no address, password, session, passport or card is in the containers' logs")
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


def add_by_card(gateway, session, amount, costs):
    """Adds money as the app does: it shows the fee, the tax on it and all of it together before it asks for a card."""
    offer = gateway.api("POST", TOP_UPS, {"amount": amount, "currency": "USD"}, session)
    shown = (offer["status"], *(offer[part]["amount"] for part in ("fee", "tax", "total")))
    check(shown == ("Offered", *costs), f"adding {amount} is offered as {shown}")
    added = gateway.api("POST", f"{TOP_UPS}/{offer['topUpId']}/card", CARD, session)
    check((added["status"], added["charged"]) == ("Added", offer["charged"]), f"the card was shown {offer['charged']}, and it became {added}")


def see_wallet(gateway, session, person):
    wallet = gateway.api("GET", "/v1/wallet", token=session)
    seen = (wallet["walletId"], wallet["person"]["status"], wallet["balances"])
    check(seen == (person["walletId"], "Approved", [{"asset": "INR", "amount": "1000.00"}]), f"the app shows the wallet as {seen}")
    moved = [(movement["kind"], movement["amount"]) for movement in gateway.api("GET", "/v1/wallet/movements", token=session)["movements"]]
    check(moved == [("MoneyAdded", "1000.00"), ("SentBack", "4519.50"), ("Payment", "480.50"), ("MoneyAdded", "5000.00")], f"the app shows these movements: {moved}")


run(__doc__, {("sign-up", 0): sign_up, ("still-there", 1): still_there})
