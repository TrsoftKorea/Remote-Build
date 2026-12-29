#!/bin/zsh
# Google Play Developer API (service account) helper.
# Usage: play.sh next <package>                     -> highest versionCode on Play + 1 (a bundle on no track may be missing: build.sh remembers its own last)
#        play.sh upload <package> <file.aab>         -> add to the app's bundles, on no track (nothing is released)
#        play.sh check                               -> sign in with the key only
# Key: $PLAY_KEY (build.sh sets it for a game with its own key) or ~/private_keys/play-service-account.json
#      (Play Console user with release rights).
set -eo pipefail
source "${0:A:h}/report.sh"
KEY=${PLAY_KEY:-~/private_keys/play-service-account.json}
[[ -f "$KEY" ]] || { fail "Google Play 키가 없습니다. 원격 빌드 설정 창에서 가져오세요."; exit 2; }
CMD=$1; PKG=$2
[[ "$CMD" == check || -n "$PKG" ]] || { echo "사용법: play.sh next|upload <패키지> [aab] | check" >&2; exit 2; }
API="https://androidpublisher.googleapis.com/androidpublisher/v3/applications/$PKG"
UP="https://androidpublisher.googleapis.com/upload/androidpublisher/v3/applications/$PKG"
# The key is unpacked into $TMP. zsh skips the EXIT trap when a signal kills it (PIPE: the PC hung up while
# this was printing) and when a function fails under errexit (ZERR), so clean up there too.
# A failing $(...) must not delete what the main shell still reads.
TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT
trap '(( ZSH_SUBSHELL )) || rm -rf "$TMP"; exit 1' ZERR PIPE HUP INT TERM
json() { python3 -I -c "import sys,json;d=json.load(open(sys.argv[1]));print(eval(sys.argv[2]))" "$@"; }

# OAuth token (JWT RS256 signed with the service account key).
json "$KEY" "d['private_key']" > "$TMP/k.pem"; chmod 600 "$TMP/k.pem"
EMAIL=$(json "$KEY" "d['client_email']")
b64() { openssl base64 -A | tr '+/' '-_' | tr -d '='; }
now=$(date +%s)
h=$(printf '{"alg":"RS256","typ":"JWT"}' | b64)
p=$(printf '{"iss":"%s","scope":"https://www.googleapis.com/auth/androidpublisher","aud":"https://oauth2.googleapis.com/token","iat":%d,"exp":%d}' "$EMAIL" $now $((now+3600)) | b64)
s=$(printf '%s.%s' "$h" "$p" | openssl dgst -sha256 -sign "$TMP/k.pem" | b64)
curl -sf -d grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer -d assertion="$h.$p.$s" https://oauth2.googleapis.com/token > "$TMP/tok.json" \
  || { fail "Google Play 키로 로그인하지 못했습니다. Google Cloud 에서 지운 키인지 확인하세요."; exit 1; }
TOK=$(json "$TMP/tok.json" "d['access_token']")
[[ "$CMD" == check ]] && { echo "== 플레이 키 로그인 확인 ($EMAIL)"; exit 0; }
call() { # method url [curl args...] -> body to stdout; prints API error and fails on HTTP >= 400
  local m=$1 u=$2; shift 2
  local code; : > "$TMP/out.json"
  code=$(curl -s -o "$TMP/out.json" -w '%{http_code}' -X "$m" -H "Authorization: Bearer $TOK" "$@" "$u") || true
  if (( code < 200 || code >= 300 )); then
    explain play "$TMP/out.json" "$code"
    return 1
  fi
  cat "$TMP/out.json"
}
# call leaves the answer in $TMP/out.json too. Reading it after call, not through a pipe, keeps python quiet when call failed.
call POST "$API/edits" -H 'Content-Type: application/json' -d '{}' > /dev/null
EDIT=$(json "$TMP/out.json" "d['id']")

case "$CMD" in
next)
  call GET "$API/edits/$EDIT/bundles" > "$TMP/bundles.json" || { call DELETE "$API/edits/$EDIT" >/dev/null 2>&1 || true; exit 1; }
  call GET "$API/edits/$EDIT/apks" > "$TMP/apks.json" || { call DELETE "$API/edits/$EDIT" >/dev/null 2>&1 || true; exit 1; }
  call DELETE "$API/edits/$EDIT" > /dev/null 2>&1 || true
  python3 -I -c "
import sys,json
v=[0]
for f,k in ((sys.argv[1],'bundles'),(sys.argv[2],'apks')):
    v+=[int(b['versionCode']) for b in json.load(open(f)).get(k,[])]
print(max(v)+1)" "$TMP/bundles.json" "$TMP/apks.json"
  ;;
upload)
  AAB=$3
  [[ -f "$AAB" ]] || { fail "올릴 파일이 없습니다: $AAB"; exit 2; }
  echo "== 구글 플레이에 앱 번들 올리기"
  call POST "$UP/edits/$EDIT/bundles?uploadType=media" -H 'Content-Type: application/octet-stream' --data-binary "@$AAB" > /dev/null
  VC=$(json "$TMP/out.json" "d['versionCode']")
  # No track: the bundle only waits in the app's bundle list, and a release is made in Play Console.
  # By default a commit pulls changes that are in review out of it and sends them again, so refuse in that case.
  call POST "$API/edits/${EDIT}:commit?changesInReviewBehavior=ERROR_IF_IN_REVIEW" > /dev/null
  echo "== 앱 번들 올림 (versionCode $VC) — 출시는 Play Console 에서 합니다"
  ;;
*) echo "사용법: play.sh next|upload <패키지> [aab]" >&2; exit 2;;
esac
