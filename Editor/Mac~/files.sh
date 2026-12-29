#!/bin/zsh
# The files built on this Mac, kept per game, and their upload.
# Usage: files.sh list <game>              -> one line per file, newest first:
#          @@file <store> <build> <version> <made> <bytes> <uploaded> <path> <commit>   (tab separated, times in epoch seconds,
#          uploaded: 0 = not yet, empty = unknown because the file is older than this list)
#        files.sh add <file> key=value...  -> remember what was built (version, app, commit), then keep the last $KEEP
#        files.sh upload <file>            -> .ipa to TestFlight, google .aab to the app's bundles on Play
# Files: ~/Project/BuildOut/games/<game>/{ios,android/google,android/onestore}/<game>-<build>.{ipa,aab,apk}, each with a <file>.info.
# Only files with an .info are ever removed, with the debug folders Unity put next to them.
set -eo pipefail
BIN="${0:A:h}"; ROOT=~/Project/BuildOut; ROOT="${ROOT:A}"; LOGROOT=~/Project/BuildLogs; KEEP=10
source "$BIN/report.sh"
get() { [[ -f "$1.info" ]] && sed -n "s/^$2=//p" "$1.info" | tail -1 || true; }   # file key; the last line of a key wins
CMD=$1

case "$CMD" in
list)
  GAME=$2; [[ -n "$GAME" ]] || { echo "사용법: files.sh list <게임>" >&2; exit 2; }
  now=$(date +%s)
  for dir in ios android/google android/onestore; do
    for f in "$ROOT/games/$GAME/$dir/$GAME"-<->.(ipa|aab|apk)(N.); do
      changed=$(stat -f %m "$f")
      if [[ ! -f "$f.info" ]]; then
        (( now - changed < 600 )) && continue   # still being written by a build
        made=$changed; uploaded=""
      else
        made=$(get "$f" made); uploaded=$(get "$f" uploaded); uploaded=${uploaded:-0}
      fi
      print -r -- "@@file"$'\t'"${dir:t}"$'\t'"${${f:t:r}##*-}"$'\t'"$(get "$f" version)"$'\t'"$made"$'\t'"$(stat -f %z "$f")"$'\t'"$uploaded"$'\t'"$f"$'\t'"$(get "$f" commit)"
    done
  done | sort -t $'\t' -k5,5nr
  echo "== 파일 목록 끝"
  ;;

add)
  F="${2:A}"; shift 2
  [[ -f "$F" ]] || { echo "파일 없음: $F" >&2; exit 2; }
  { echo "made=$(date +%s)"; for pair in "$@"; do print -r -- "${pair//$'\n'/ }"; done; } > "$F.info"
  mark "made $F"
  kept=("${F:h}"/*.info(N.om))
  for i in "${(@)kept[KEEP+1,-1]}"; do
    [[ -n "$i" ]] || continue
    old="${i%.info}"; echo "== 오래된 파일 지움 ${old:t}"
    rm -rf "$old" "$i" "${old:r}"_(BackUpThisFolder|BurstDebugInformation)_*(N/)
  done
  ;;

upload)
  F="${2:A}"
  [[ -f "$F" ]] || { fail "맥에 이 파일이 없습니다. 목록을 새로고침하세요." "$F"; exit 2; }
  GAME=""; [[ "$F" == "$ROOT/games/"* ]] && { GAME="${F#$ROOT/games/}"; GAME="${GAME%%/*}"; game_keys "$GAME"; }
  step upload
  echo "== 업로드 ${F:t}"
  # A build may replace or remove the file while it is sent, so send an instant copy (APFS clone).
  JOB="$ROOT/.jobs/$$"; trap 'rm -rf "$JOB"' EXIT
  trap '(( ZSH_SUBSHELL )) || rm -rf "$JOB"; exit 1' ZERR PIPE HUP INT TERM
  mkdir -p "$JOB" "$LOGROOT"; COPY="$JOB/${F:t}"; cp -c "$F" "$COPY" 2>/dev/null || cp "$F" "$COPY"
  case "$F" in
  *.ipa)
    ENVF=${ASC_ENV:-$HOME/private_keys/asc.env}
    [[ -f "$ENVF" ]] || { fail "App Store Connect 키가 없습니다. 원격 빌드 설정 창에서 가져오세요."; exit 2; }
    source "$ENVF"; LOG="$LOGROOT/${F:t:r}-upload.log"
    # altool finds AuthKey_<id>.p8 by folder only; point it at this key's folder.
    API_PRIVATE_KEYS_DIR="${ASC_KEY_PATH:h}" xcrun altool --upload-app -f "$COPY" -t ios --apiKey "$ASC_KEY_ID" --apiIssuer "$ASC_ISSUER_ID" > "$LOG" 2>&1 \
      || { tail -20 "$LOG"; explain altool "$LOG"; exit 1; }
    grep -i "UPLOAD SUCCEEDED\|Delivery UUID" "$LOG" || true
    ;;
  */android/google/*.aab)
    PKG=$(get "$F" app)
    [[ -n "$PKG" ]] || PKG=$(awk '/applicationIdentifier:/{f=1;next} f&&/Android:/{print $2;exit}' "$ROOT/games/$GAME/src/ProjectSettings/ProjectSettings.asset" 2>/dev/null) || true
    [[ -n "$PKG" ]] || { fail "이 파일의 패키지 이름을 알 수 없습니다. 다시 빌드한 뒤 올리세요."; exit 2; }
    zsh "$BIN/play.sh" upload "$PKG" "$COPY"
    ;;
  *) fail "원스토어 파일과 apk 는 올릴 수 없습니다."; exit 2;;
  esac
  [[ -f "$F.info" ]] || echo "made=$(stat -f %m "$F")" > "$F.info"
  echo "uploaded=$(date +%s)" >> "$F.info"
  echo "== 업로드 완료"
  ;;

*) echo "사용법: files.sh list|add|upload" >&2; exit 2;;
esac
