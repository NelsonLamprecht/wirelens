#!/usr/bin/env bash
# End-to-end engine smoke tests for wirelens (see README.md).
# usage: tests/engine-smoke/run.sh
# env:   PROXY_PORT (8877)  HTTP_PORT (9001)  TLS_PORT (9443)  OUT_DIR (tests/engine-smoke/out)
#        KEEP_WORK=1 keeps the temp work dir
set -euo pipefail

HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
REPO=$(cd "$HERE/../.." && pwd)
PROXY_PORT=${PROXY_PORT:-8877}
HTTP_PORT=${HTTP_PORT:-9001}
TLS_PORT=${TLS_PORT:-9443}
OUT_DIR=${OUT_DIR:-$HERE/out}
PROXY="http://127.0.0.1:$PROXY_PORT"
CA_NAME=wirelens-engine-smoke-ca

# The proxy under test must be reached directly; ambient proxies / CA overrides would break the test.
unset HTTPS_PROXY HTTP_PROXY https_proxy http_proxy ALL_PROXY all_proxy NO_PROXY no_proxy \
      SSL_CERT_FILE SSL_CERT_DIR CURL_CA_BUNDLE REQUESTS_CA_BUNDLE

# media_server.py imports sabr.py; don't leave a __pycache__ folder in the repo.
export PYTHONDONTWRITEBYTECODE=1

rm -rf "$OUT_DIR"; mkdir -p "$OUT_DIR"
WORK=$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/wirelens-smoke.XXXXXX")
WWW=$WORK/www; SAVED=$WORK/saved; PKI=$WORK/pki; PUB=$WORK/publish
mkdir -p "$WWW" "$SAVED" "$PKI"

DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}
ROOT_PEM=$DATA_HOME/wirelens/wirelensRoot.pem

FAILS=0; PIDS=(); CA_INSTALLED=0
pass() { echo "PASS: $*"; }
fail() { echo "FAIL: $*"; FAILS=$((FAILS+1)); }
info() { echo "--- $*"; }
SUDO=""; [ "$(id -u)" -eq 0 ] || SUDO=sudo

cleanup() {
  local rc=$?
  set +e
  for pid in "${PIDS[@]:-}"; do [ -n "$pid" ] && kill -TERM -- "-$pid" 2>/dev/null; done
  sleep 0.5
  for pid in "${PIDS[@]:-}"; do [ -n "$pid" ] && kill -KILL -- "-$pid" 2>/dev/null; done
  if [ "$CA_INSTALLED" = 1 ]; then
    $SUDO rm -f "/usr/local/share/ca-certificates/$CA_NAME.crt"
    $SUDO update-ca-certificates --fresh >/dev/null 2>&1
  fi
  [ -d "$WORK/saved" ] && cp -r "$WORK/saved" "$OUT_DIR/saved-media" 2>/dev/null
  [ "${KEEP_WORK:-0}" = 1 ] || rm -rf "$WORK"
  exit $rc
}
trap cleanup EXIT
trap 'exit 130' INT TERM

# Start a command in its own session with default SIGINT handling (a plain `cmd &` from a
# non-interactive shell would ignore SIGINT). Sets LAUNCHED_PID; stdout+stderr go to $OUT_DIR/$1.log.
launch() {
  local name=$1; shift
  python3 -c 'import os,signal,sys
os.setsid(); signal.signal(signal.SIGINT, signal.SIG_DFL)
os.execvp(sys.argv[1], sys.argv[1:])' "$@" >"$OUT_DIR/$name.log" 2>&1 &
  LAUNCHED_PID=$!
  PIDS+=("$LAUNCHED_PID")
}

# wait_for PID DESC TIMEOUT_SECONDS COMMAND...  (poll until COMMAND succeeds)
wait_for() {
  local pid=$1 desc=$2 tmo=$3; shift 3
  local end=$((SECONDS+tmo))
  until "$@" >/dev/null 2>&1; do
    kill -0 "$pid" 2>/dev/null || { echo "ERROR: process for $desc exited early"; return 1; }
    [ $SECONDS -lt $end ] || { echo "ERROR: timeout waiting for $desc"; return 1; }
    sleep 0.2
  done
}

port_free() { ! (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null; }
for p in $PROXY_PORT $HTTP_PORT $TLS_PORT; do
  port_free "$p" || { echo "ERROR: port $p already in use"; exit 2; }
done

# ---------------------------------------------------------------- test PKI
info "generating throwaway test CA and localhost certificate"
openssl req -x509 -newkey rsa:2048 -nodes -keyout "$PKI/ca.key" -out "$PKI/ca.crt" -days 2 \
  -subj "/CN=wirelens engine smoke test CA" -addext "basicConstraints=critical,CA:TRUE" \
  -addext "keyUsage=critical,keyCertSign,cRLSign" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -keyout "$PKI/server.key" -out "$PKI/server.csr" \
  -subj "/CN=localhost" 2>/dev/null
printf 'subjectAltName=DNS:localhost,IP:127.0.0.1\nbasicConstraints=CA:FALSE\nkeyUsage=digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\n' > "$PKI/san.ext"
openssl x509 -req -in "$PKI/server.csr" -CA "$PKI/ca.crt" -CAkey "$PKI/ca.key" -CAcreateserial \
  -out "$PKI/server.crt" -days 2 -extfile "$PKI/san.ext" 2>/dev/null
# trust it for .NET's outgoing TLS (the proxy validates the upstream certificate)
$SUDO install -m 644 "$PKI/ca.crt" "/usr/local/share/ca-certificates/$CA_NAME.crt"
CA_INSTALLED=1
$SUDO update-ca-certificates >"$OUT_DIR/update-ca-certificates.log" 2>&1

# ---------------------------------------------------------------- media fixtures + build
info "generating media fixtures"
"$HERE/fixtures/gen-media.sh" "$WWW" "$TLS_PORT" >"$OUT_DIR/gen-media.log" 2>&1 \
  || { cat "$OUT_DIR/gen-media.log"; exit 1; }

info "publishing wirelens CLI"
dotnet publish "$REPO/src/Wirelens.Cli/Wirelens.Cli.csproj" -c Release -o "$PUB" \
  >"$OUT_DIR/publish.log" 2>&1 || { tail -30 "$OUT_DIR/publish.log"; exit 1; }
if [ -x "$PUB/wirelens" ]; then CLI=("$PUB/wirelens"); else CLI=(dotnet "$PUB/wirelens.dll"); fi

# ---------------------------------------------------------------- start everything
info "starting fixture servers and wirelens"
launch http-server python3 "$HERE/fixtures/server.py" --port "$HTTP_PORT"; HTTP_PID=$LAUNCHED_PID
launch media-server python3 "$HERE/fixtures/media_server.py" --port "$TLS_PORT" --root "$WWW" \
  --cert "$PKI/server.crt" --key "$PKI/server.key"; MEDIA_PID=$LAUNCHED_PID
launch wirelens "${CLI[@]}" --port "$PROXY_PORT" --decrypt --media "$SAVED" --ffmpeg "$(command -v ffmpeg)"
CLI_PID=$LAUNCHED_PID

wait_for "$HTTP_PID" "http fixture server" 20 curl -sf "http://127.0.0.1:$HTTP_PORT/hello"
wait_for "$MEDIA_PID" "media fixture server" 20 curl -sf --cacert "$PKI/ca.crt" "https://localhost:$TLS_PORT/clip.mp4" -r 0-0
wait_for "$CLI_PID" "wirelens status page" 60 bash -c "curl -sf http://127.0.0.1:$PROXY_PORT/ | grep -q 'wirelens is running'"
[ -s "$ROOT_PEM" ] || { echo "ERROR: root CA not found at $ROOT_PEM"; exit 1; }

CURL=(curl -sS --max-time 60 -x "$PROXY")
H="http://127.0.0.1:$HTTP_PORT"

# check NAME EXPECTED ACTUAL
check() { if [ "$2" = "$3" ]; then pass "$1"; else fail "$1 (expected '$2', got '$3')"; fi; }

# ---------------------------------------------------------------- a. HTTP
info "a. HTTP through the proxy"
check "http: GET /hello" "hello world" "$("${CURL[@]}" "$H/hello" || true)"
check "http: gzip JSON (decoded)" "wirelens|1,2,3" \
  "$("${CURL[@]}" --compressed "$H/json-gzip" | python3 -c 'import json,sys; d=json.load(sys.stdin); print(d["name"]+"|"+",".join(map(str,d["items"])))' 2>/dev/null || true)"
check "http: gzip JSON (raw bytes keep Content-Encoding)" "gzip" \
  "$("${CURL[@]}" -D - -o /dev/null "$H/json-gzip" | tr -d '\r' | awk 'tolower($1)=="content-encoding:"{print $2}')"
check "http: chunked response" "first second third" "$("${CURL[@]}" "$H/chunked" || true)"
check "http: Connection: close body" "body until close" "$("${CURL[@]}" "$H/close" || true)"
"${CURL[@]}" -o "$WORK/big.bin" "$H/big" || true
check "http: 5 MB download md5" "$(head -c 5242880 /dev/zero | tr '\0' x | md5sum | cut -d' ' -f1)" \
  "$(md5sum < "$WORK/big.bin" | cut -d' ' -f1)"
head -c 307200 /dev/urandom > "$WORK/upload.bin"
check "http: POST Content-Length 300 KB" "received 307200 bytes" \
  "$("${CURL[@]}" --data-binary @"$WORK/upload.bin" -H 'Content-Type: application/octet-stream' "$H/echo" || true)"
check "http: POST Transfer-Encoding: chunked 300 KB" "received 307200 bytes" \
  "$("${CURL[@]}" --data-binary @"$WORK/upload.bin" -H 'Content-Type: application/octet-stream' -H 'Transfer-Encoding: chunked' "$H/echo" || true)"
HEAD_OUT=$("${CURL[@]}" -I "$H/hello" | tr -d '\r' || true)
check "http: HEAD (status 200, Content-Length 12345)" "HTTP/1.1 200 OK|12345" \
  "$(echo "$HEAD_OUT" | head -1)|$(echo "$HEAD_OUT" | awk 'tolower($1)=="content-length:"{print $2}')"
check "http: 204 No Content" "204|0" "$("${CURL[@]}" -o /dev/null -w '%{http_code}|%{size_download}' "$H/204" || true)"

# ---------------------------------------------------------------- b. status page
info "b. status page and root certificate"
check "status page says 'wirelens is running'" "yes" \
  "$("${CURL[@]}" --noproxy '*' "$PROXY/" | grep -q 'wirelens is running' && echo yes || echo no)"
curl -sS --max-time 20 -o "$WORK/root.cer" "$PROXY/wirelensRoot.cer" || true
if [ -s "$WORK/root.cer" ] && openssl x509 -inform DER -in "$WORK/root.cer" -noout -subject >/dev/null 2>&1; then
  pass "/wirelensRoot.cer downloads a non-empty DER certificate ($(wc -c < "$WORK/root.cer") bytes)"
else fail "/wirelensRoot.cer is not a non-empty DER certificate"; fi

# ---------------------------------------------------------------- c. HTTPS decryption
info "c. HTTPS decryption"
S="https://localhost:$TLS_PORT"
rc=0; "${CURL[@]}" --cacert "$ROOT_PEM" -o "$WORK/clip.dl" -w '%{http_code}' "$S/clip.mp4" >"$WORK/clip.code" || rc=$?
if [ "$rc" = 0 ] && [ "$(cat "$WORK/clip.code")" = 200 ] && cmp -s "$WORK/clip.dl" "$WWW/clip.mp4"; then
  pass "https: clip.mp4 via proxy with wirelens CA is 200 and byte-identical ($(wc -c < "$WORK/clip.dl") bytes)"
else fail "https: clip.mp4 via proxy with wirelens CA (curl rc=$rc, code=$(cat "$WORK/clip.code" 2>/dev/null))"; fi
rc=0; "${CURL[@]}" -o /dev/null "$S/clip.mp4" 2>"$WORK/noca.err" || rc=$?
if [ "$rc" = 60 ]; then pass "https: without the wirelens CA the client rejects the certificate (curl rc=60)"
else fail "https: expected curl rc=60 without CA, got rc=$rc"; fi

# ---------------------------------------------------------------- d. concurrency
info "d. concurrency (100 parallel mixed requests)"
one() {
  local i=$1 out
  case $((i % 6)) in
    0) out=$(curl -sS --max-time 60 -x "$PROXY" "$H/hello") && [ "$out" = "hello world" ] ;;
    1) out=$(curl -sS --max-time 60 -x "$PROXY" --compressed "$H/json-gzip") && [[ "$out" == *'"wirelens"'* ]] ;;
    2) out=$(curl -sS --max-time 60 -x "$PROXY" "$H/chunked") && [ "$out" = "first second third" ] ;;
    3) out=$(curl -sS --max-time 60 -x "$PROXY" -o /dev/null -w '%{http_code}' "$H/204") && [ "$out" = 204 ] ;;
    4) out=$(curl -sS --max-time 60 -x "$PROXY" --data-binary @"$WORK/upload.bin" "$H/echo") && [ "$out" = "received 307200 bytes" ] ;;
    5) out=$(curl -sS --max-time 60 -x "$PROXY" --cacert "$ROOT_PEM" "$S/hls_ts/master.m3u8") && [[ "$out" == '#EXTM3U'* ]] ;;
  esac && echo ok || echo "fail $i"
}
export -f one; export PROXY H S WORK ROOT_PEM
CONC=$(seq 1 100 | xargs -P 30 -I{} bash -c 'one {}' || true)
OKS=$(echo "$CONC" | grep -c '^ok$' || true)
if [ "$OKS" = 100 ]; then pass "concurrency: 100/100 parallel requests succeeded"
else fail "concurrency: only $OKS/100 succeeded ($(echo "$CONC" | grep -v '^ok$' | head -5 | tr '\n' ' '))"; fi

# ---------------------------------------------------------------- e. media
info "e. media capture (player simulation, then SIGINT)"
if WL_PROXY="$PROXY" WL_CA="$ROOT_PEM" WL_BASE="$S/" WL_WWW="$WWW" \
   python3 "$HERE/fixtures/player.py" >"$OUT_DIR/player.log" 2>&1; then
  pass "media: player simulation completed"
else fail "media: player simulation failed (see $OUT_DIR/player.log)"; tail -5 "$OUT_DIR/player.log"; fi

kill -INT "$CLI_PID"
end=$((SECONDS+120)); while kill -0 "$CLI_PID" 2>/dev/null && [ $SECONDS -lt $end ]; do sleep 0.3; done
if kill -0 "$CLI_PID" 2>/dev/null; then fail "media: wirelens did not exit within 120 s after SIGINT"
else pass "media: wirelens exited after SIGINT"; fi

if python3 "$HERE/check_media.py" "$SAVED" "$OUT_DIR/wirelens.log" 8 3 2 14 20 20 8 20 20 20 16; then
  pass "media: 8 saved files, 3 skipped as protected, 2 as unsupported, durations/streams/sync/decode all OK"
else fail "media: output verification failed"; fi

echo
if [ "$FAILS" -eq 0 ]; then echo "ALL CHECKS PASSED (runtime ${SECONDS}s)"; else echo "$FAILS CHECK(S) FAILED (runtime ${SECONDS}s)"; fi
[ "$FAILS" -eq 0 ]
