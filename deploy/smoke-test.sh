#!/usr/bin/env bash
# Checks the container stack from the outside, through the HTTPS proxy. Start it first:
#   docker compose --profile gateway up -d --build --wait
# Then run deploy/smoke-test.sh from anywhere. It needs curl, and the stack running with a local certificate
# (GATEWAY_TLS=internal, the default). It makes failed sign-in attempts, so it pauses nothing but its own address.
set -euo pipefail
cd "$(dirname "$0")/.."

domain="${GATEWAY_DOMAIN:-localhost}"
https_port="${GATEWAY_HTTPS_PORT:-443}"
http_port="${GATEWAY_HTTP_PORT:-80}"
base="https://${domain}:${https_port}"
compose=(docker compose --profile gateway)
work="$(mktemp -d)"
alone="" # a second proxy, while there is one
trap 'rm -rf -- "${work:?}"; [[ -z "$alone" ]] || docker stop --time 1 "$alone" >/dev/null' EXIT

failed() { echo "FAILED: $*" >&2; exit 1; }
passed() { echo "ok: $*"; }

# Caddy's local certificate authority signed the certificate; trust it for these requests only. Right after the
# stack starts, Caddy may still be making it.
for _ in $(seq 1 30); do
  "${compose[@]}" cp proxy:/data/caddy/pki/authorities/local/root.crt "$work/root.crt" >/dev/null 2>&1 && break
  sleep 1
done
[[ -s "$work/root.crt" ]] || failed "the proxy has no local certificate authority (is GATEWAY_TLS=internal?)"
https() { curl --silent --show-error --cacert "$work/root.crt" --resolve "${domain}:${https_port}:127.0.0.1" "$@"; }
for _ in $(seq 1 30); do
  https --output /dev/null "$base/health" 2>/dev/null && break
  sleep 1
done

status=$(https --output "$work/environment.json" --write-out '%{http_code}' "$base/v1/environment")
[[ "$status" == 200 ]] || failed "GET /v1/environment over HTTPS answered $status"
grep -q '"mode":"Sandbox"' "$work/environment.json" || failed "the API is not in sandbox mode"
grep -q '"realFundsMovement":false' "$work/environment.json" || failed "the API allows real money"
passed "HTTPS with a certificate that verifies; the API is in sandbox mode"

redirect=$(curl --silent --output /dev/null --write-out '%{http_code} %{redirect_url}' \
  --resolve "${domain}:${http_port}:127.0.0.1" "http://${domain}:${http_port}/health")
[[ "$redirect" == 308\ https://* ]] || failed "plain HTTP was not redirected to HTTPS: $redirect"
passed "plain HTTP is redirected to HTTPS"

https --dump-header "$work/headers.txt" --output /dev/null "$base/review"
grep -qi '^strict-transport-security:' "$work/headers.txt" || failed "no Strict-Transport-Security header"
grep -qi "^content-security-policy:.*frame-ancestors 'none'" "$work/headers.txt" || failed "the console lost its content security policy"
if grep -qi '^server:' "$work/headers.txt"; then failed "the proxy names its software"; fi
grep -q '^HTTP/[0-9.]* 200' "$work/headers.txt" || failed "the console did not answer from this machine"
passed "security headers are set, and the console answers from a private network"

# The wallet's app for browsers comes from the same address, under rules of its own for what its page may use. It is a few
# megabytes, so it is sent compressed, and only once: after that a browser is told that it is still the same.
https --dump-header "$work/headers.txt" --output "$work/app.html" "$base/wallet/"
grep -q '^HTTP/[0-9.]* 200' "$work/headers.txt" || failed "the wallet's app did not answer"
grep -q '<title>Test wallet</title>' "$work/app.html" || failed "what answers at /wallet/ is not the wallet's app"
grep -qi "^content-security-policy: default-src 'none'; script-src 'self' 'wasm-unsafe-eval';" "$work/headers.txt" ||
  failed "the wallet's app lost its content security policy"
https --location --output "$work/led.html" "$base/wallet"
cmp -s "$work/led.html" "$work/app.html" || failed "$base/wallet does not lead to the wallet's app"
app="$base/wallet/main.dart.wasm"
plain=$(https --output "$work/app.wasm" --write-out '%{size_download} %{content_type}' "$app")
sent=$(https --header 'Accept-Encoding: gzip' --dump-header "$work/headers.txt" --output "$work/app.wasm.gz" --write-out '%{size_download}' "$app")
[[ "$plain" == *" application/wasm" ]] || failed "the wallet's app is sent as something else: $plain"
(( sent * 2 < ${plain% *} )) || failed "the wallet's app is not sent compressed: $sent of ${plain% *} bytes"
cmp -s <(gzip --decompress --stdout "$work/app.wasm.gz") "$work/app.wasm" || failed "the wallet's app is not the same after it was compressed"
tag=$(sed -n 's/^etag: *//Ip' "$work/headers.txt" | tr -d '\r')
status=$(https --header 'Accept-Encoding: gzip' --header "If-None-Match: $tag" --output /dev/null --write-out '%{http_code}' "$app")
[[ -n "$tag" && "$status" == 304 ]] || failed "the wallet's app is sent again although it is still the same: $status"
https --header 'Accept-Encoding: gzip' --dump-header "$work/headers.txt" --output /dev/null "$base/merchant"
! grep -qi '^content-encoding:' "$work/headers.txt" || failed "more than the wallet's app is compressed: how small an answer gets says something about what is in it"
passed "the wallet's app is there: $(( sent / 1024 )) KB of $(( ${plain% *} / 1024 )) KB are sent of its largest part, and only once"

# Behind the proxy, each client has its own sign-in limit: this machine uses up its attempts, then a client inside
# the proxy's container (another address) still gets an ordinary answer, not 429. There are 10 attempts a minute, and
# somebody at this machine may have signed in just before.
attempt='{"username":"smoke-test","password":"not a real password","code":"000000"}'
codes=""
for _ in $(seq 1 11); do
  codes+="$(https --output /dev/null --write-out '%{http_code}' -H 'Content-Type: application/json' --data "$attempt" "$base/v1/review/sign-in") "
  [[ "$codes" != *429* ]] || break
done
[[ "$codes" =~ ^(401\ ){1,10}429\ $ ]] || failed "sign-in attempts from this machine answered: $codes"
other=$("${compose[@]}" exec -T proxy wget -q -O /dev/null --no-check-certificate --header 'Content-Type: application/json' \
  --post-data "$attempt" https://localhost/v1/review/sign-in 2>&1 || true)
[[ "$other" == *"401"* ]] || failed "another client was not given its own limit: $other"
passed "sign-in attempts are limited per client, by the address the proxy saw"

# The console and review API answer only from GATEWAY_REVIEW_FROM: with a network that excludes this machine,
# they disappear while the rest of the API stays up.
GATEWAY_REVIEW_FROM=192.0.2.0/24 "${compose[@]}" up -d --wait proxy >/dev/null 2>&1
for path in /review /v1/review/queue /v1/review/sign-in; do
  status=$(https --output /dev/null --write-out '%{http_code}' "$base$path")
  [[ "$status" == 404 ]] || { "${compose[@]}" up -d --wait proxy >/dev/null 2>&1; failed "$path answered $status from outside GATEWAY_REVIEW_FROM"; }
done
status=$(https --output /dev/null --write-out '%{http_code}' "$base/health")
merchant=$(https --output /dev/null --write-out '%{http_code}' "$base/merchant")
"${compose[@]}" up -d --wait proxy >/dev/null 2>&1
[[ "$status" == 200 ]] || failed "the API was unreachable while the review paths were closed"
[[ "$merchant" == 200 ]] || failed "the merchants' page answered $merchant from outside GATEWAY_REVIEW_FROM"
passed "review paths answer only from GATEWAY_REVIEW_FROM, and the merchants' page from anywhere"

# A customer's payment link is their only credential, so the proxy's access log must not keep it. Both kinds of page
# (cards and UPI, crypto) are asked for with made-up links, which the API answers with "not found"; the log must show a
# placeholder where the link was, and the path after it. The same goes for what a merchant searches its payments for.
order_link="0123456789abcdef0123456789abcdef.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
crypto_link="fedcba9876543210fedcba9876543210.BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"
https --output /dev/null "$base/checkout/$order_link/status"
https --output /dev/null "$base/pay/$crypto_link?problem=x"
https --output /dev/null "$base/v1/account/payments?find=customer-0815&limit=7"
# The API understands capitals and an encoded dot as well, a link may stand somewhere else in an address, and a browser may name
# the page it came from.
https --output /dev/null "$base/CHECKOUT/${order_link/./%2E}/status"
https --output /dev/null "$base/PAY/${crypto_link/./%2E}"
https --output /dev/null "$base/v1/account/payments?FIND=customer-0815"
https --output /dev/null "$base/health?from=$order_link"
https --output /dev/null --referer "$base/pay/$crypto_link" "$base/health"
sleep 1
log="$("${compose[@]}" logs --no-color proxy 2>&1)"
grep -q '/checkout/\[hidden\]/status' <<<"$log" || failed "the proxy's log does not show a checkout link as a placeholder"
grep -q '/pay/\[hidden\]?problem=x' <<<"$log" || failed "the proxy's log does not show a payment link as a placeholder"
grep -qE '/payments\?find=\[hidden\](&|\\u0026)limit=7' <<<"$log" || failed "the proxy's log does not show a merchant's search as a placeholder"
if grep -qF -e "${order_link%%.*}" -e "${order_link#*.}" -e "${crypto_link%%.*}" -e "${crypto_link#*.}" -e customer-0815 <<<"$log"; then
  failed "the proxy wrote a customer's payment link, or what a merchant searched for, to its log"
fi
passed "customers' payment links and merchants' searches are not written to the proxy's log"

# When the API cannot be reached, the proxy also writes the request to its log of errors, which must not hold them either.
# That is tried on a second proxy with nothing behind it, so that nobody is cut off from the running one.
image="$(docker inspect --format '{{.Config.Image}}' "$("${compose[@]}" ps -q proxy)")"
alone="$(docker run --detach --rm --network none --volume "$PWD/deploy/Caddyfile:/etc/caddy/Caddyfile:ro" "$image")"
alone_asks() { docker exec "$alone" wget -q -T 5 -O /dev/null --no-check-certificate "https://localhost$1" >/dev/null 2>&1 || true; }
for _ in $(seq 1 30); do
  alone_asks "/checkout/$order_link/status"
  docker logs "$alone" 2>&1 | grep -q 'http.log.error' && break
  sleep 1
done
alone_asks "/v1/account/payments?find=customer-0815&limit=7"
sleep 1
errors="$(docker logs "$alone" 2>&1 | grep 'http.log.error' || true)"
docker stop --time 1 "$alone" >/dev/null
alone=""
grep -q '/checkout/\[hidden\]/status' <<<"$errors" || failed "the proxy's log of errors does not show a checkout link as a placeholder"
grep -q '/payments?find=\[hidden\]' <<<"$errors" || failed "the proxy's log of errors does not show a merchant's search as a placeholder"
if grep -qF -e "${order_link%%.*}" -e "${order_link#*.}" -e customer-0815 <<<"$errors"; then
  failed "the proxy wrote a customer's payment link, or what a merchant searched for, to its log of errors"
fi
passed "nor to its log of errors, when the API cannot be reached"

echo "All container checks passed."
