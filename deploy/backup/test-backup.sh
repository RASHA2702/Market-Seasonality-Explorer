#!/usr/bin/env bash
# Checks backups end to end on a running stack (docker compose --profile gateway up -d --build --wait) whose
# BACKUP_AGE_RECIPIENTS holds the public half of the key in BACKUP_TEST_KEY (a throwaway key file). With
# SMOKE_MERCHANT_KEY set, it first creates four paid orders, so the backup holds ledger entries, payment attempts and
# bank transfer money: one paid through the sandbox API, and three paid the way a customer does on the hosted page,
# through the HTTPS proxy and the real database: by card (a typed test card and the bank's one-time password), by
# netbanking (approved at the bank) and by bank transfer (a wrong amount, which is sent back, then the right one). It
# also opens a person's wallet, adds test money and pays a test shop out of it.
# With ONBOARDING_FILE set to the file of deploy/onboarding-test.py, it also runs a gateway on the restored copy, as
# after a real recovery, where the merchant that script took on must still be able to sign in and use its key.
# CI runs it after deploy/onboarding-test.py and deploy/smoke-test.sh.
set -euo pipefail
cd "$(dirname "$0")/../.."

key_file="${BACKUP_TEST_KEY:?Set BACKUP_TEST_KEY to the private key file for BACKUP_AGE_RECIPIENTS}"
compose=(docker compose --profile gateway)
db="$(sed -n 's/^POSTGRES_DB=//p' .env)"
db_user="$(sed -n 's/^POSTGRES_USER=//p' .env)"
backups="${BACKUP_DIR:-./backups}"
work="$(mktemp -d)"
second="" # a gateway on the restored copy, while there is one
trap 'rm -rf -- "${work:?}"; [[ -z "$second" ]] || docker rm --force "$second" >/dev/null' EXIT

failed() { echo "FAILED: $*" >&2; exit 1; }
passed() { echo "ok: $*"; }
sql() { "${compose[@]}" exec -T postgres psql -qXAt -U "$db_user" -d "$1" -c "$2"; }
restore() { "${compose[@]}" run --rm -T -v "$(realpath "$2"):/run/secrets/backup-key:ro" backup gateway-restore "$1" "${3:-}" 2>&1; }

if [[ -n "${SMOKE_MERCHANT_KEY:-}" ]]; then
  "${compose[@]}" cp proxy:/data/caddy/pki/authorities/local/root.crt "$work/root.crt" >/dev/null 2>&1
  api() { curl --silent --show-error --fail --cacert "$work/root.crt" -H "Authorization: Bearer $SMOKE_MERCHANT_KEY" -H 'Content-Type: application/json' "$@"; }
  api -X POST https://localhost/v1/settlement/wallets --data '{"network":"ethereum","address":"0x1111111111111111111111111111111111111111"}' >/dev/null || true
  new_order() {
    local quote
    quote="$(api -X POST https://localhost/v1/quotes --data '{"sourceCurrency":"INR","sourceAmount":"10000.00","destinationAsset":"USDC@ethereum"}' | sed -n 's/.*"quoteId":"\([^"]*\)".*/\1/p')"
    api -X POST https://localhost/v1/orders -H "Idempotency-Key: backup-test-$1-$(date +%s)" --data "{\"quoteId\":\"$quote\",\"customerId\":\"cust_verified\"}"
  }
  # Let an order finish, so nothing changes in the database between the backup and the comparison.
  finish_order() {
    local status=""
    for _ in $(seq 1 60); do
      status="$(api "https://localhost/v1/orders/$1" | python3 -c 'import json, sys; print(json.load(sys.stdin)["status"])')"
      [[ "$status" == Completed ]] && break
      if [[ "$status" == CryptoSent ]]; then api -X POST "https://localhost/v1/sandbox/orders/$1/confirm" >/dev/null || true; fi
      sleep 1
    done
    [[ "$status" == Completed ]] || failed "the test order $1 did not complete (it is $status)"
  }

  order="$(new_order sandbox | sed -n 's/.*"orderId":"\([^"]*\)".*/\1/p')"
  api -X POST "https://localhost/v1/sandbox/orders/$order/pay" >/dev/null
  finish_order "$order"
  passed "created, paid and completed order $order"

  # The other orders are paid on the hosted page, as a customer pays them.
  links=()
  page() { curl --silent --show-error --cacert "$work/root.crt" "$@"; }
  # Creates an order and sets $order and $checkout, the link to its page.
  open_order() {
    local created
    created="$(new_order "$1")"
    order="$(sed -n 's/.*"orderId":"\([^"]*\)".*/\1/p' <<<"$created")"
    checkout="$(sed -n 's/.*"checkoutUrl":"\([^"]*\)".*/\1/p' <<<"$created")"
    [[ "$checkout" == https://localhost/checkout/* ]] || failed "the order's checkout link is $checkout"
    links+=("$checkout")
  }
  # Sends a form of the page (its path, then its fields); the page answers every form with a redirect back to itself.
  submit() {
    local path="$1" field location form=()
    shift
    for field in "$@"; do form+=(--data-urlencode "$field"); done
    location="$(page --output /dev/null --write-out '%{redirect_url}' -X POST "$checkout/$path" "${form[@]}")"
    [[ "$location" == "$checkout" ]] || failed "the page answered $path ($1) with: $location"
  }
  # Sets $html to the page as it is now, and $attempt to the payment it asks the customer to answer.
  see_attempt() {
    html="$(page "$checkout")"
    attempt="$(sed -n 's/.*name="attempt" value="\([0-9a-f-]*\)".*/\1/p' <<<"$html" | head -n 1)"
    [[ -n "$attempt" ]] || failed "the page has no attempt to answer"
  }
  received() { grep -q 'Payment received' <<<"$(page "$checkout")" || failed "the checkout page does not show the payment as received"; }

  open_order card
  grep -q 'name="card_number"' <<<"$(page "$checkout")" || failed "the checkout page has no card form"
  expiry="12/$(printf '%02d' $(( ($(date +%Y) + 2) % 100 )))"
  submit pay method=card 'card_number=4242 4242 4242 4242' "card_expiry=$expiry" card_code=737
  see_attempt
  grep -q 'Enter the code from your bank' <<<"$html" || failed "the checkout page did not ask for the one-time password"
  # The page may name the card by its last four digits, and the sandbox help lists the published test numbers; nothing else.
  shown="$(python3 -c 'import re, sys; print(re.sub(r"<details class=\"sandbox-help\">.*?</details>", "", sys.stdin.read(), flags=re.S))' <<<"$html")"
  ! grep -qE '4242 ?4242' <<<"$shown" || failed "the page shows more of the card number than its last four digits"
  submit authenticate "attempt=$attempt" code=123456
  received
  finish_order "$order"
  passed "a customer paid order $order on the hosted page with a typed card and a one-time password, through the proxy"

  open_order netbanking
  submit pay method=netbanking bank=sandbox-bank
  see_attempt
  grep -q 'Approve at the bank' <<<"$html" || failed "the checkout page did not send the customer to their bank"
  submit authenticate "attempt=$attempt" approve=yes
  received
  finish_order "$order"
  passed "a customer paid order $order by netbanking, approved at the bank"

  open_order transfer
  submit pay method=bank_transfer
  see_attempt
  grep -q 'Account number' <<<"$html" || failed "the checkout page did not show the account to send the money to"
  submit sandbox-transfer "attempt=$attempt" send=wrong
  see_attempt
  grep -q 'SBXRET-' <<<"$html" || failed "the checkout page does not say the wrong amount was sent back"
  submit sandbox-transfer "attempt=$attempt" send=exact
  received
  finish_order "$order"
  passed "a customer paid order $order by bank transfer; a wrong amount sent first went back"

  opened="$(curl --silent --show-error --fail --cacert "$work/root.crt" -X POST https://localhost/v1/sandbox/wallets)"
  wallet="$(python3 -c 'import json, sys; print(json.load(sys.stdin)["wallet"]["walletId"])' <<<"$opened")"
  wallet_token="$(python3 -c 'import json, sys; print(json.load(sys.stdin)["token"])' <<<"$opened")"
  of_wallet() { curl --silent --show-error --fail --cacert "$work/root.crt" -H "Authorization: Bearer $wallet_token" -H 'Content-Type: application/json' "$@"; }
  of_wallet -X POST https://localhost/v1/sandbox/wallet/money -H 'Idempotency-Key: backup-test-1' --data '{"amount":5000}' >/dev/null
  of_wallet -X POST https://localhost/v1/sandbox/wallet/payments -H 'Idempotency-Key: backup-test-2' --data '{"shop":"Test Tea Stall","amount":480.50}' >/dev/null
  grep -q '"amount":"4519.50"' <<<"$(of_wallet https://localhost/v1/wallet)" || failed "the wallet does not have 4519.50 left in it"
  passed "a person's wallet was opened, filled and spent from"

  # A payment link stood in every address above, and in every answer that sent the browser back to the page.
  log="$("${compose[@]}" logs --no-color proxy 2>&1)"
  grep -q '/checkout/\[hidden\]/pay' <<<"$log" || failed "the proxy's log does not show the payments"
  for link in "${links[@]}"; do
    if grep -qF -e "${link##*.}" <<<"$log"; then failed "the proxy wrote the payment link of a paid order to its log"; fi
  done
  if grep -qF -e "$wallet_token" <<<"$log"; then failed "the proxy wrote the token of a wallet to its log"; fi
  passed "the payment links of these orders and the token of the wallet are not in the proxy's log"
fi

[[ "$(docker inspect --format '{{.State.Health.Status}}' "$("${compose[@]}" ps -q backup)")" == healthy ]] || failed "the backup container is not healthy"
"${compose[@]}" exec -T backup gateway-backup > "$work/backup.log" 2>&1 || { cat "$work/backup.log"; failed "a backup run failed"; }
grep -q 'restore check passed' "$work/backup.log" || { cat "$work/backup.log"; failed "the backup was not checked by restoring it"; }
newest="$("${compose[@]}" exec -T backup sh -c 'ls -t /backups/gateway-*.dump.age | head -n 1')"
newest="$(basename "$newest")"
passed "backed up and restore-checked: $newest"
[[ "$(sql "$db" "SELECT count(*) FROM ops.backup_run WHERE succeeded AND file = '$newest'")" == 1 ]] || failed "the backup was not recorded in the database"
passed "the backup is recorded in the database, where alerts watch it"

header="$("${compose[@]}" exec -T backup head -c 21 "/backups/$newest")"
[[ "$header" == "age-encryption.org/v1" ]] || failed "the backup is not age-encrypted"
if "${compose[@]}" exec -T backup grep -q PGDMP "/backups/$newest"; then failed "the backup contains an unencrypted dump"; fi
passed "the backup file is encrypted"

restore "$newest" "$key_file" gateway_restore_test > "$work/restore.log" || { cat "$work/restore.log"; failed "restoring with the right key failed"; }
grep -q 'restore check passed' "$work/restore.log" || { cat "$work/restore.log"; failed "the restored database was not checked"; }
for table in ledger.journal_entry ledger.journal_line gateway.order_event gateway.payment_order gateway.payment_attempt gateway.payment_attempt_event \
  gateway.bank_credit gateway.bank_credit_event wallet.wallet wallet.balance wallet.movement wallet.session \
  wallet.holder wallet.holder_guard wallet.holder_session wallet.holder_access_event \
  wallet.person_check wallet.holder_action; do
  live="$(sql "$db" "SELECT count(*) FROM $table")"
  copy="$(sql gateway_restore_test "SELECT count(*) FROM $table")"
  [[ "$copy" == "$live" ]] || failed "$table: $copy rows restored, $live in the live database"
done
if [[ -n "${SMOKE_MERCHANT_KEY:-}" ]]; then
  [[ "$(sql gateway_restore_test 'SELECT count(*) FROM ledger.journal_entry')" -gt 0 ]] || failed "the restored ledger is empty"
  # The test orders were paid through the gateway's own processor, so their payment attempts and history must be in the copy, by
  # every method, with the two bank transfers: the one that paid and the one that went back.
  methods="$(sql gateway_restore_test "SELECT string_agg(DISTINCT method, ' ' ORDER BY method) FROM gateway.payment_attempt WHERE status = 'CAPTURED'")"
  [[ "$methods" == *BANK_TRANSFER*CARD*NETBANKING* ]] || failed "the restored payments are by: $methods"
  credits="$(sql gateway_restore_test "SELECT string_agg(status, ' ' ORDER BY status) FROM gateway.bank_credit")"
  [[ "$credits" == *APPLIED*RETURNED* ]] || failed "the restored bank transfers are: $credits"
  held="$(sql gateway_restore_test "SELECT trim_scale(amount) || ' after ' || movement_count FROM wallet.balance WHERE wallet_id = '$wallet'")"
  [[ "$held" == "4519.5 after 2" ]] || failed "the restored wallet holds: $held"
fi
passed "restored with the private key into a new database that matches the live one"

if [[ -n "${ONBOARDING_FILE:-}" ]]; then
  # The same image and settings as the running gateway, down to the key that merchants' secrets are encrypted with; only the database differs.
  second="$(POSTGRES_DB=gateway_restore_test "${compose[@]}" run --detach --no-deps --publish 127.0.0.1::8080 api)"
  address="http://$(docker port "$second" 8080 | head -n 1)"
  for _ in $(seq 1 60); do
    curl --silent --fail --output /dev/null "$address/health" && break
    sleep 1
  done
  ./deploy/onboarding-test.py still-there "$ONBOARDING_FILE" "$address" || { docker logs "$second" 2>&1 | tail -n 40; failed "a gateway on the restored copy does not know the merchant"; }
  docker rm --force "$second" >/dev/null
  second=""
fi
sql postgres 'DROP DATABASE gateway_restore_test' >/dev/null

"${compose[@]}" run --rm --no-deps -T backup age-keygen > "$work/wrong-key.txt" 2>/dev/null
if restore "$newest" "$work/wrong-key.txt" gateway_restore_wrong_key > "$work/wrong.log"; then failed "another key opened the backup"; fi
grep -q 'could not decrypt' "$work/wrong.log" || { cat "$work/wrong.log"; failed "a wrong key was not reported as such"; }
passed "no other key opens the backup"

# Damage one byte of a copy. The ciphertext is different every time, so a fixed byte would, now and then (1 in 256), be the byte
# already there and damage nothing: if the copy is still identical to the original, write another byte.
"${compose[@]}" exec -T backup sh -c "
  cp /backups/$newest /backups/damaged-test.dump.age
  printf 'x' | dd of=/backups/damaged-test.dump.age bs=1 seek=400 conv=notrunc 2>/dev/null
  if cmp -s /backups/$newest /backups/damaged-test.dump.age; then printf 'y' | dd of=/backups/damaged-test.dump.age bs=1 seek=400 conv=notrunc 2>/dev/null; fi
  ! cmp -s /backups/$newest /backups/damaged-test.dump.age"
if restore damaged-test.dump.age "$key_file" gateway_restore_damaged > "$work/damaged.log"; then failed "a damaged backup was restored"; fi
"${compose[@]}" exec -T backup rm -f /backups/damaged-test.dump.age
passed "a damaged backup is refused"

if restore "$newest" "$key_file" "$db" > "$work/live.log"; then failed "a restore overwrote the live database"; fi
grep -q 'refusing to restore over the live database' "$work/live.log" || { cat "$work/live.log"; failed "restoring over the live database was not refused clearly"; }
passed "the live database can never be the restore target"

if [[ -n "$(sed -n 's/^BACKUP_COPY_TO=//p' .env)" ]]; then
  "${compose[@]}" exec -T backup test -f "/backups/offsite-copy/$newest" || failed "the backup was not copied off-site"
  passed "the backup was copied to the off-site destination"
fi

echo "All backup checks passed."
