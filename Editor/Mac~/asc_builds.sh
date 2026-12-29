#!/bin/zsh
# Usage: asc_builds.sh list|next <bundle_id>   (key: see asc_token.sh)
source "${0:A:h}/report.sh"
BUNDLE=$2
[[ -n "$BUNDLE" ]] || { echo "사용법: asc_builds.sh list|next <번들 ID>" >&2; exit 2; }
tok=$(zsh "${0:A:h}/asc_token.sh") || exit 2
api="https://api.appstoreconnect.apple.com/v1"
said() { # answer with its status line -> what Apple says about the error
  print -r -- "${1%$'\n'*}" | python3 -I -c "import sys,json
for e in json.load(sys.stdin).get('errors',[])[:3]: print(e.get('detail') or e.get('title') or '')" 2>/dev/null || true
}
get() { # url -> body
  local r code; r=$(curl -s -w '\n%{http_code}' -H "Authorization: Bearer $tok" "$1") || true
  code=${r##*$'\n'}
  case $code in
    2*) print -r -- "${r%$'\n'*}";;
    401) fail "App Store Connect 키로 로그인하지 못했습니다. 키를 지웠거나 Issuer ID 가 다른지 확인하세요."; return 1;;
    403) fail "App Store Connect 가 이 키로 조회하는 것을 허용하지 않았습니다. 키의 역할이 앱 관리 이상인지, 동의하지 않은 약관이 있는지 확인하세요." ${(f)"$(said "$r")"}; return 1;;
    000) fail "맥이 App Store Connect 에 연결하지 못했습니다."; return 1;;
    *) fail "App Store Connect 조회가 실패했습니다(HTTP $code)." ${(f)"$(said "$r")"}; return 1;;
  esac
}
apps=$(get "$api/apps?filter%5BbundleId%5D=$BUNDLE") || exit 1
app=$(print -r -- "$apps" | python3 -I -c "import sys,json;d=json.load(sys.stdin)['data'];print(d[0]['id']) if d else sys.exit(1)") \
  || { fail "App Store Connect 에 번들 ID $BUNDLE 앱이 없습니다. 앱을 먼저 만드세요."; exit 1; }
if [[ "$1" == next ]]; then
  builds=$(get "$api/builds?filter%5Bapp%5D=$app&limit=200&fields%5Bbuilds%5D=version") || exit 1
  print -r -- "$builds" | python3 -I -c "import sys,json
v=[int(b['attributes']['version']) for b in json.load(sys.stdin)['data'] if b['attributes']['version'].isdigit()]
print(max(v,default=0)+1)"
else
  builds=$(get "$api/builds?filter%5Bapp%5D=$app&sort=-uploadedDate&limit=5") || exit 1
  print -r -- "$builds" | python3 -I -c "import sys,json
for b in json.load(sys.stdin)['data']:
    a=b['attributes'];print(a['version'],a['processingState'],a['uploadedDate'])"
fi
