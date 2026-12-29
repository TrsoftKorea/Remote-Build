#!/bin/zsh
# Release build on this Mac from a pushed commit: git -> Unity -> (iOS: Xcode/archive/TestFlight | Android: aab/apk -> Play)
# Shipped in the 원격 빌드 package (Editor/Mac~). Its 원격 빌드 window installs a newer copy here by itself
# (VERSION in this folder) — edit the package copy, not this one.
# Usage: build.sh --platform ios|android --repo URL [--commit SHA|branch] [--upload] [--build N]
#                 [--store google|onestore] [--format aab|apk]
#   --commit   default origin/main. --upload: iOS -> App Store Connect, Android google aab -> the app's bundles on Play (no release).
#   --build    iOS build number / Android versionCode (default: store's last + 1).
#   Android defaults: --store google --format aab. onestore: file only (no upload); format defaults to apk.
#   --repo     git URL of the game. Each repo gets its own folder ~/Project/BuildOut/games/<name>/
#              (src + Unity Library cache, android outputs, optional build.conf).
# Upload keys per game (registered from the 원격 빌드 window): ~/.truebase/keys/<name>/{asc.env, play.json} -> ASC_ENV, PLAY_KEY.
#              Missing -> this Mac's defaults (~/private_keys/asc.env, ~/private_keys/play-service-account.json).
# Unity: the version in the commit's ProjectSettings/ProjectVersion.txt, from /Applications/Unity/Hub/Editor/<ver>[-x86_64],
#        one that runs on this CPU and has the platform module. Missing -> installed with ~/.unity/bin/unity (Unity CLI,
#        changeset from m_EditorVersionWithRevision, accepts module EULAs), log $LOG/unity-install.log.
# Per-game build.conf (zsh, optional): IOS_METHOD, ANDROID_METHOD (Unity -executeMethod), SIGNING (file that must exist
#        for Android), TEAM (Apple team). Defaults: the package's TrueBase.Editor.MacBuild.MacBuildEntry.* and
#        SIGNING=~/.truebase/signing/<game>.json {"keystorePass","aliasPass","keystorePath"(optional)}, passed as -signing.
#        The game repo's ProjectSettings/TrueBaseMacBuild.json {iosMethod, androidMethod, appleTeam} wins over build.conf.
#        No TEAM -> ios_build.sh finds it (upload key, Player Settings, signing certificate).
# A branch without the 원격 빌드 package gets it added to this checkout only, when the default build method is used.
# Output: ~/Project/BuildOut/games/<name>/{ios,android/<store>}/<name>-<build>.{ipa,aab,apk}, the last ones kept (files.sh); logs ~/Project/BuildLogs/.
# Last lines: "== IPA: <path> ..." or "== 파일: <path> ...", then "== 완료" on success.
# Progress and the reason of a failure are printed for the window as "@@" lines (report.sh) when TB_MARKS=1.
# Exit: 0 ok, 1 failed, 2 bad args / missing key or signing file, 130 cancelled.
set -eo pipefail
PLATFORM=""; COMMIT=origin/main; UPLOAD=0; BUILD=""; STORE=google; FORMAT=""; REPO=""
while (( $# )); do case "$1" in
  --platform) PLATFORM="$2"; shift;; --commit) COMMIT="$2"; shift;; --upload) UPLOAD=1;;
  --build) BUILD="$2"; shift;; --store) STORE="$2"; shift;; --format) FORMAT="$2"; shift;; --repo) REPO="$2"; shift;;
  *) echo "모르는 인자: $1" >&2; exit 2;; esac; shift; done
[[ "$PLATFORM" == (ios|android) ]] || { echo "--platform ios|android 필요" >&2; exit 2; }
[[ -n "$REPO" ]] || { echo "--repo 필요" >&2; exit 2; }
[[ "$STORE" == (google|onestore) ]] || { echo "--store google|onestore" >&2; exit 2; }
[[ -z "$FORMAT" ]] && { [[ "$STORE" == google ]] && FORMAT=aab || FORMAT=apk; }
[[ "$FORMAT" == (aab|apk) ]] || { echo "--format aab|apk" >&2; exit 2; }

BIN="${0:A:h}"; ROOT=~/Project/BuildOut; LOGROOT=~/Project/BuildLogs
# 게임 이름은 저장소 주소의 마지막 이름. 창(MacBuildProjectSection.GameNameAsync)과 같은 규칙이다.
GAME=$REPO; while [[ "$GAME" == */ ]]; do GAME=${GAME%/}; done; GAME=${GAME##*[/:]}; [[ "${GAME:l}" == *.git ]] && GAME=${GAME%????}
[[ "$GAME" =~ '^[A-Za-z0-9_-][A-Za-z0-9._-]*$' ]] || { echo "--repo 가 이상함: $REPO" >&2; exit 2; }
GDIR="$ROOT/games/$GAME"; SRC="$GDIR/src"
IOS_METHOD=TrueBase.Editor.MacBuild.MacBuildEntry.Ios; ANDROID_METHOD=TrueBase.Editor.MacBuild.MacBuildEntry.Android
SIGNING="$HOME/.truebase/signing/$GAME.json"; TEAM=""
source "$BIN/lock.sh"; source "$BIN/report.sh"
game_keys "$GAME"
[[ -f "$GDIR/build.conf" ]] && source "$GDIR/build.conf"
CHILD=""; FILE=""
cleanup() {
  [[ -n "$CHILD" ]] && kill -TERM "$CHILD" 2>/dev/null && sleep 2 && kill -KILL "$CHILD" 2>/dev/null
  # Only the build that holds the lock: a cancelled one still waiting would kill the Unity of the build it waits for.
  (( HAVE_LOCK )) && pkill -KILL -f "Unity.*-projectPath $SRC" 2>/dev/null || true
  # Unity is gone now: what a failed Android build left behind must not show up in the list as a file to upload.
  [[ -n "$FILE" && ! -f "$FILE.info" ]] && rm -f "$FILE"
  build_unlock
}
trap cleanup EXIT
trap 'rc=$?; cleanup; trap - EXIT; exit $rc' ZERR   # zsh skips EXIT trap on errexit
trap 'trap "" PIPE INT TERM HUP; cleanup; { echo "== 취소됨"; } 2>/dev/null || true; exit 130' INT TERM HUP
run() { "$@" & CHILD=$!; wait $CHILD; local rc=$?; CHILD=""; return $rc; }   # child killable on cancel

step prepare   # before anything the lock prints: the window takes a "== " line without a step as a command that reports none
build_lock "$PLATFORM 준비 중"
step prepare
mkdir -p "$LOGROOT" "$GDIR"; LOG="$LOGROOT/$GAME-$PLATFORM-$(date +%m%d-%H%M)"; mkdir -p "$LOG"

# 1) Source at the requested commit, clean (Library kept for speed).
echo "== 소스 받기 ($GAME $COMMIT)"
[[ -d "$SRC/.git" ]] || git clone -q --no-checkout "$REPO" "$SRC" 2> "$LOG/git.log" || { explain git "$LOG/git.log"; exit 1; }
cd "$SRC"
git remote set-url origin "$REPO"
git fetch -q --prune origin 2> "$LOG/git.log" || { explain git "$LOG/git.log"; exit 1; }
SHA=$(git rev-parse --verify -q "$COMMIT^{commit}" || git rev-parse --verify -q "origin/$COMMIT^{commit}") \
  || { fail "커밋을 찾지 못했습니다. 깃허브에 올라가 있는지 확인하세요: $COMMIT"; exit 2; }
# Big files kept in Git LFS need git-lfs here; without it checkout fails half-way.
if git show "$SHA:.gitattributes" 2>/dev/null | grep -q "filter=lfs" && ! git lfs version >/dev/null 2>&1; then
  fail "맥에 git-lfs 를 설치해야 합니다. 이 저장소는 큰 파일을 Git LFS 로 둡니다."; exit 2
fi
git checkout -q -f --detach "$SHA" 2> "$LOG/git.log" || { explain git "$LOG/git.log"; exit 1; }
git reset -q --hard "$SHA"; git clean -q -ffd
COMMITTED=$(git log -1 --format='%h %s' | cut -c1-80); echo "== 커밋 $COMMITTED"
# Per-game settings committed in the game repo (원격 빌드 › 게임 전용 빌드 함수) win over build.conf.
GCFG=ProjectSettings/TrueBaseMacBuild.json
if [[ -f "$GCFG" ]]; then
  CFG=$(/usr/bin/python3 -I -c 'import json,sys
d=json.load(open(sys.argv[1],encoding="utf-8-sig"))
for k in ("iosMethod","androidMethod","appleTeam"): print(k, str(d.get(k) or "").strip())' "$GCFG") \
    || { fail "게임 전용 빌드 함수를 읽지 못했습니다: $GCFG"; exit 2; }
  while read -r K V; do
    [[ -z "$V" ]] && continue
    case $K in
      iosMethod|androidMethod) [[ "$V" =~ '^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+$' ]] \
        || { fail "게임 전용 빌드 함수의 이름이 틀립니다: $V"; exit 2; } ;;
      appleTeam) [[ "$V" =~ '^[A-Z0-9]{10}$' ]] || { fail "$GCFG 의 Apple 팀 ID 가 틀립니다: $V"; exit 2; } ;;
    esac
    case $K in iosMethod) IOS_METHOD=$V;; androidMethod) ANDROID_METHOD=$V;; appleTeam) TEAM=$V;; esac
  done <<< "$CFG"
  echo "== 게임 전용 빌드 함수: iOS $IOS_METHOD · Android $ANDROID_METHOD${TEAM:+ · 팀 $TEAM}"
fi
# The default build method lives in the 원격 빌드 package. A branch cut before the package was added has none:
# add it to the manifest here. The checkout is reset for every build, so the branch itself is not touched.
[[ "$PLATFORM" == ios ]] && METHOD=$IOS_METHOD || METHOD=$ANDROID_METHOD
MANIFEST=Packages/manifest.json; MB=com.truesoft.macbuild
if [[ "$METHOD" == TrueBase.Editor.MacBuild.MacBuildEntry.* && -f "$MANIFEST" && ! -d "Packages/$MB" ]] \
   && ! grep -q "\"$MB\"" "$MANIFEST" && ! git grep -q "class MacBuildEntry" -- 'Assets/*.cs' 'Packages/*.cs'; then
  /usr/bin/python3 -I -c 'import json,sys
p,n,u=sys.argv[1:]
d=json.load(open(p,encoding="utf-8-sig"))
d.setdefault("dependencies",{})[n]=u
json.dump(d,open(p,"w",encoding="utf-8"),indent=2,ensure_ascii=False)' "$MANIFEST" "$MB" https://github.com/TrsoftKorea/TrueBase-MacBuild.git \
    || { fail "패키지 목록을 읽지 못했습니다: $MANIFEST"; exit 2; }
  echo "== 이 브랜치에 원격 빌드 패키지가 없어 이번 빌드에만 넣음"
fi
build_lock_label "$GAME $PLATFORM ${SHA:0:8}"

# 2) Unity version from the project; must run on this CPU and have the platform module.
UVER=$(awk '/^m_EditorVersion:/{print $2}' ProjectSettings/ProjectVersion.txt 2>/dev/null) || true
[[ -n "$UVER" ]] || { fail "저장소 맨 위에 유니티 프로젝트가 없습니다(ProjectSettings/ProjectVersion.txt)."; exit 2; }
[[ "$PLATFORM" == ios ]] && { MODULE=iOSSupport; MODNAME=iOS; } || { MODULE=AndroidPlayer; MODNAME=Android; }
UNITY=""; ARCH=$(uname -m); HAS_EDITOR=0
find_unity() {
  UNITY=""; HAS_EDITOR=0
  for d in /Applications/Unity/Hub/Editor/$UVER-$ARCH /Applications/Unity/Hub/Editor/$UVER; do
    b="$d/Unity.app/Contents/MacOS/Unity"
    [[ -x "$b" ]] && lipo -archs "$b" 2>/dev/null | grep -qw "$ARCH" || continue
    HAS_EDITOR=1
    [[ -d "$d/PlaybackEngines/$MODULE" || -d "$d/Unity.app/Contents/PlaybackEngines/$MODULE" ]] || continue
    UNITY="$b"; return 0
  done
  return 1
}
if ! find_unity; then
  # Not here yet: install the editor (or just the platform module) with the Unity CLI. First time only, can take tens of minutes.
  UCLI=~/.unity/bin/unity
  [[ -x $UCLI ]] || { fail "맥에 유니티 $UVER ($MODNAME 모듈, $ARCH)를 설치해야 합니다. 유니티 설치 도구가 없습니다: $UCLI"; exit 2; }
  [[ "$PLATFORM" == ios ]] && MOD=ios || MOD=android
  CS=$(awk '/^m_EditorVersionWithRevision:/{gsub(/[()]/,"",$3); print $3}' ProjectSettings/ProjectVersion.txt)
  build_lock_label "$GAME 유니티 $UVER 설치"; step install
  if (( HAS_EDITOR )); then
    echo "== 유니티 $UVER 에 $MODNAME 모듈 설치 (처음 한 번, 수십 분)"
    run $UCLI install-modules --editor-version "$UVER" -a "$ARCH" -m "$MOD" --cm --accept-eula -y > "$LOG/unity-install.log" 2>&1 || ICODE=$?
  else
    echo "== 유니티 $UVER 설치 ($MODNAME 모듈, 처음 한 번, 수십 분)"
    CSARG=(); [[ -n "$CS" ]] && CSARG=(--changeset "$CS")
    run $UCLI install "$UVER" "${CSARG[@]}" -a "$ARCH" -m "$MOD" --cm --accept-eula -y > "$LOG/unity-install.log" 2>&1 || ICODE=$?
  fi
  build_lock_label "$GAME $PLATFORM ${SHA:0:8}"
  find_unity || { tail -15 "$LOG/unity-install.log"; fail "맥에 유니티 $UVER ($MODNAME 모듈)를 설치하지 못했습니다(코드 ${ICODE:-0})." "맥의 기록: $LOG/unity-install.log"; exit 1; }
fi
echo "== 유니티 $UVER (${${UNITY%/Unity.app/*}:t})"

unity() { # method extra-args... ; log to $LOG/unity.log
  step unity
  echo "== 유니티 빌드 (처음엔 가져오기로 오래 걸림, 로그 $LOG/unity.log)"
  local rc=0
  run "$UNITY" -batchmode -quit -nographics -projectPath "$SRC" -buildTarget "$1" -executeMethod "$2" "${@:3}" -logFile "$LOG/unity.log" || rc=$?
  if (( rc != 0 )); then
    grep -E "error|Error|\[CloneBuild\]|\[MacBuild\]|\[(Remote Build|원격 빌드)\]" "$LOG/unity.log" | grep -v "^UnityEngine" | tail -15 || true
    explain unity "$LOG/unity.log" "$rc"
    (( rc == 2 )) && exit 2
    exit 1
  fi
  grep -E "\[(CloneBuild|MacBuild|Remote Build|원격 빌드)\] 끝" "$LOG/unity.log" | tail -1 || true
}

if [[ "$PLATFORM" == ios ]]; then
  XC="$GDIR/xcode/${GAME}_xcode"; rm -rf "$XC"; mkdir -p "${XC:h}"
  unity iOS "$IOS_METHOD" -output "$XC"
  ARGS=("$XC" --keep "$GDIR/ios/$GAME" --commit "$COMMITTED"); (( UPLOAD )) && ARGS+=(--upload); [[ -n "$BUILD" ]] && ARGS+=(--build "$BUILD"); [[ -n "$TEAM" ]] && ARGS+=(--team "$TEAM")
  BUILD_LOCK_HELD=1 run zsh "$BIN/ios_build.sh" "${ARGS[@]}"
  exit 0   # ios_build.sh printed "== 완료"
fi

# Android
[[ -z "$SIGNING" || -f "${~SIGNING}" ]] || { fail "Android 서명이 없습니다. 원격 빌드 설정 창에서 가져오세요." "맥의 파일: $SIGNING"; exit 2; }
SIGNARG=(); [[ -n "$SIGNING" ]] && SIGNARG=(-signing "${~SIGNING}")
# Package from ProjectSettings (Android). onestore builds may switch it inside Unity; only google uses it here.
PKG=$(awk '/applicationIdentifier:/{f=1;next} f&&/Android:/{print $2;exit}' ProjectSettings/ProjectSettings.asset)
[[ -n "$PKG" ]] || { fail "Player Settings 에 Android 패키지 이름이 없습니다."; exit 1; }
echo "== 패키지 $PKG"
OUT="$GDIR/android/$STORE"; mkdir -p "$OUT"; COUNTED=0
if [[ -z "$BUILD" ]]; then
  COUNTED=1
  if [[ "$STORE" == google ]]; then
    BUILD=$(zsh "$BIN/play.sh" next "$PKG") || { fail "Google Play 에서 마지막 버전 번호를 받지 못했습니다."; exit 2; }
  else
    BUILD=1
  fi
  # Every file made here keeps its own number, uploaded or not. Play may not list a bundle that is on no track either.
  last=$(cat "$OUT/last_build" 2>/dev/null || echo 0)
  (( last + 1 > BUILD )) && BUILD=$((last + 1))
  while [[ -e "$OUT/$GAME-$BUILD.aab" || -e "$OUT/$GAME-$BUILD.apk" ]]; do BUILD=$((BUILD + 1)); done
fi
echo "== versionCode $BUILD ($STORE, $FORMAT)"
FILE="$OUT/$GAME-$BUILD.$FORMAT"; rm -f "$FILE" "$FILE.info"
unity Android "$ANDROID_METHOD" -format "$FORMAT" -store "$STORE" -versionCode "$BUILD" -output "$FILE" "${SIGNARG[@]}"
[[ -f "$FILE" ]] || { fail "빌드 함수가 성공으로 끝났지만 결과 파일이 없습니다. 빌드 함수가 -output 자리에 파일을 만드는지 확인하세요." "맥의 파일: $FILE"; exit 1; }
echo "== 파일: $FILE ($(du -h "$FILE" | cut -f1), versionCode $BUILD)"
# Not for a number given by hand (--build): the next one would go on from there.
if (( COUNTED )); then echo "$BUILD" > "$OUT/last_build"; fi
zsh "$BIN/files.sh" add "$FILE" "version=$(awk '/^ *bundleVersion:/{print $2; exit}' ProjectSettings/ProjectSettings.asset)" "app=$PKG" "commit=$COMMITTED"

if (( UPLOAD )); then
  if [[ "$STORE" == google && "$FORMAT" == aab ]]; then
    run zsh "$BIN/files.sh" upload "$FILE"
  else
    echo "== 업로드 생략: 원스토어·apk 는 파일만 만듭니다"
  fi
else
  echo "== 업로드 생략 (--upload 로 올림)"
fi
echo "== 완료"
