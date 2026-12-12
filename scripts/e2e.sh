#!/usr/bin/env bash
# End-to-end check against a running purchase-request sample (samples/Eolent.Samples.PurchaseRequests) and a mail catcher.
#   BASE=http://127.0.0.1:5188 CATCHER=http://127.0.0.1:8097 scripts/e2e.sh
# It depends on: the sample's /demo endpoints, the catcher's GET /received (an `items` list of raw messages) and the subjects of the module's mails
# ("Approval needed: <title>", "Reminder: approval needed for <title>", Approvals.Mail.* in i18n/en.json); a changed subject fails the step that names it.
# Titles carry a per-run tag, so mail of an earlier run in the catcher never satisfies a check.
# Checks: submit, My approvals, four-eyes refusal, approve through both steps, reject, the reminder e-mail in the catcher.
set -euo pipefail
BASE=${BASE:-http://127.0.0.1:5188}
CATCHER=${CATCHER:-http://127.0.0.1:8097}
tokens=$(curl -sf "$BASE/demo/tokens")
tok() { echo "$tokens" | python3 -c "import sys,json;print(json.load(sys.stdin)['$1'])"; }
call() { # who method path [body] -> prints "status body"
  local who=$1 method=$2 path=$3 body=${4:-}
  curl -s -o /tmp/e2e.out -w '%{http_code}' -X "$method" -H "Authorization: Bearer $(tok "$who")" -H 'Content-Type: application/json' ${body:+-d "$body"} "$BASE$path"; echo " $(cat /tmp/e2e.out)"
}
RUN=$RANDOM$RANDOM
# Polls the catcher until a message with this subject line arrives (here-strings: a pipe into grep -q can fail under pipefail on a large history).
wait_mail() {
  local subject=$1 m=""
  for i in $(seq 1 30); do m=$(curl -sf "$CATCHER/received" || true); grep -q "Subject: $subject" <<<"$m" && return 0; sleep 1; done
  echo "no mail with the subject '$subject': ${m:0:300}" >&2; return 1
}
fail() { echo "FAIL: $*" >&2; exit 1; }
field() { python3 -c "import sys,json;d=json.loads(sys.stdin.read().split(' ',1)[1]);print(eval(sys.argv[1]))" "$1"; }

echo "1. Ann submits a purchase of 900 (budget owner, then finance)"
r=$(call ann POST /demo/purchase-requests '{"title":"Laptops '$RUN'","amount":900}'); echo "${r:0:3}" | grep -q 201 || fail "submit: $r"
req=$(echo "$r" | field "d['approvalRequestId']")
id=$(echo "$r" | field "d['id']")

echo "2. Bob (budget owner) sees it in My approvals"
r=$(call bob GET /api/v1/approvals/inbox); echo "$r" | grep -q "$req" || fail "inbox of bob: $r"

echo "3. Ann cannot decide her own request"
r=$(call ann POST "/api/v1/approvals/requests/$req/actions/decide" '{"step":0,"outcome":"approve"}'); echo "${r:0:3}" | grep -q 403 || fail "own request should be 403: $r"

echo "4. Bob approves step 1; Carol (finance) approves step 2"
r=$(call bob POST "/api/v1/approvals/requests/$req/actions/decide" '{"step":0,"outcome":"approve"}'); echo "${r:0:3}" | grep -q 200 || fail "bob: $r"
r=$(call carol GET /api/v1/approvals/inbox); echo "$r" | grep -q "$req" || fail "inbox of carol: $r"
r=$(call carol POST "/api/v1/approvals/requests/$req/actions/decide" '{"step":1,"outcome":"approve"}'); echo "${r:0:3}" | grep -q 200 || fail "carol: $r"

echo "5. The purchase becomes approved (event subscriber)"
for i in $(seq 1 20); do r=$(call ann GET /demo/purchase-requests); echo "$r" | grep -q '"status":"approved"' && break; sleep 1; done
echo "$r" | grep -q '"status":"approved"' || fail "status not approved: $r"

echo "6. A second request (100, one step) is rejected by Bob"
r=$(call ann POST /demo/purchase-requests '{"title":"Chairs","amount":100}'); req2=$(echo "$r" | field "d['approvalRequestId']")
r=$(call bob POST "/api/v1/approvals/requests/$req2/actions/decide" '{"step":0,"outcome":"reject","comment":"Not this quarter"}'); echo "${r:0:3}" | grep -q 200 || fail "reject: $r"
for i in $(seq 1 20); do r=$(call ann GET /demo/purchase-requests); echo "$r" | grep -q '"status":"rejected"' && break; sleep 1; done
echo "$r" | grep -q '"status":"rejected"' || fail "status not rejected: $r"

echo "7. The e-mail caught by the mail catcher (assignment mail to Bob)"
wait_mail "Approval needed: Laptops $RUN" || fail "no assignment mail for this request"
m=$(curl -sf "$CATCHER/received")
echo "$m" | python3 -c "import sys,json;print('   mails caught:',len(json.load(sys.stdin)['items']))"
echo "8. The reminder job sends a reminder for a request that is still waiting"
r=$(call ann POST /demo/purchase-requests '{"title":"Monitors '$RUN'","amount":300}'); echo "${r:0:3}" | grep -q 201 || fail "submit 3: $r"
curl -sf -o /dev/null -X POST -H "Authorization: Bearer $(tok erin)" -H "Idempotency-Key: e2e-$RANDOM-$RANDOM" "$BASE/api/v1/jobs/Approvals.Reminders.Run/actions/run" || fail "job run"
wait_mail "Reminder: approval needed for Monitors $RUN" || fail "no reminder mail"
echo "9. Bob, an approver and not the requester, lists the request without any read permission"
r=$(call bob GET /api/v1/approvals/requests); grep -q "$req" <<<"$r" || fail "bob does not see a request he decided: $r"

echo "10. Ann withdraws a request and the purchase becomes withdrawn (event subscriber)"
r=$(call ann POST /demo/purchase-requests '{"title":"Cables '$RUN'","amount":50}'); echo "${r:0:3}" | grep -q 201 || fail "submit 4: $r"
req4=$(echo "$r" | field "d['approvalRequestId']")
r=$(call ann POST "/api/v1/approvals/requests/$req4/actions/withdraw"); echo "${r:0:3}" | grep -qE "^(200|204)" || fail "withdraw: $r"
for i in $(seq 1 20); do r=$(call ann GET /demo/purchase-requests); grep -q '"status":"withdrawn"' <<<"$r" && break; sleep 1; done
grep -q '"status":"withdrawn"' <<<"$r" || fail "status not withdrawn: $r"
echo "OK"
