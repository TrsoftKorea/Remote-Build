#!/bin/zsh
# iOS: Unity Xcode project -> archive -> ipa [-> App Store Connect upload]
# Usage: ios_build.sh <xcode_project_dir> [--upload] [--build N] [--team TEAMID] [--keep <folder>/<name> --commit <text>]
#  - --keep (set by build.sh): the ipa is kept as <folder>/<name>-<build>.ipa in the list of files.sh.
#  - App (bundle ID, version) is read from the Xcode project, so any game works.
#  - One build at a time on this Mac: a later call waits for the earlier one.
#  - The project folder is snapshotted (APFS clone) at start, so a new transfer
#    into the same folder during a build does not affect it.
#  - BUILD_LOCK_HELD=1 (set by build.sh): caller holds the lock and owns the folder;
#    no snapshot, no locking, build the folder in place.
#  - App Store Connect key: $ASC_ENV (set by build.sh for a game with its own key) or ~/private_keys/asc.env.
#  - Team: --team, else the Xcode project's team (Player Settings › iOS › Signing Team ID), else ASC_TEAM_ID in that key file,
#    else the team of the signing certificates when all of them are one team. Never guessed: more than one team stops the build.
#  - Signing certificates: build keychain (keys.sh import-cert), its password in ~/private_keys/build-keychain.pw.
set -eo pipefail
SRC=""; UPLOAD=0; BUILD=""; TEAM=""; KEEP=""; COMMITTED=""
while (( $# )); do case "$1" in
  --upload) UPLOAD=1;; --build) BUILD="$2"; shift;; --team) TEAM="$2"; shift;; --keep) KEEP="$2"; shift;; --commit) COMMITTED="$2"; shift;; *) SRC="$1";; esac; shift; done
SRC="${SRC:A}"
[[ -d "$SRC/Unity-iPhone.xcodeproj" ]] || { echo "Xcode 프로젝트 폴더가 아님: $SRC" >&2; exit 2; }
BIN="${0:A:h}"; ROOT=~/Project/BuildOut; LOGROOT=~/Project/BuildLogs
KC=~/Library/Keychains/build.keychain-db; KCPW=~/private_keys/build-keychain.pw
source "$BIN/report.sh"
step archive   # before the key checks: Unity is done by now, so they must not read as a failed Unity build
ENVF=${ASC_ENV:-$HOME/private_keys/asc.env}
[[ -f "$ENVF" ]] || { fail "App Store Connect 키가 없습니다. 원격 빌드 설정 창에서 가져오세요."; exit 2; }
source "$ENVF"
TEAM_FROM="게임 저장소의 설정 파일"
[[ -f "$KC" && -f "$KCPW" ]] || { fail "Apple 배포 인증서가 없습니다. 원격 빌드 설정 창에서 가져오세요."; exit 2; }
JOB="$ROOT/.jobs/$$"; HELD=${BUILD_LOCK_HELD:-0}
source "$BIN/lock.sh"
mkdir -p "$ROOT/.jobs" "$LOGROOT"
# Remove snapshots left by builds that were killed outright.
for d in "$ROOT"/.jobs/*(N/); do kill -0 "${d:t}" 2>/dev/null || rm -rf "$d"; done

# The signing key is in both the login keychain and KC, and codesign takes the first one on the search list.
# With the screen locked the login keychain is locked too -> errSecInternalComponent. So KC goes first during a build.
keychain_order() { # first|restore
  local -a others; others=(${(f)"$(security list-keychains -d user | sed -e 's/^ *"//' -e 's/"$//')"}); others=(${others:#$KC})
  [[ "$1" == first ]] && security list-keychains -d user -s "$KC" $others || security list-keychains -d user -s $others
}
KC_FIRST=0
cleanup() {
  (( KC_FIRST )) && { keychain_order restore || true; KC_FIRST=0; }
  (( HELD )) || rm -rf "$JOB"
  build_unlock
}
trap cleanup EXIT
trap 'rc=$?; cleanup; trap - EXIT; exit $rc' ZERR   # zsh skips EXIT trap on errexit
trap 'trap "" PIPE INT TERM HUP; cleanup; { echo "== 취소됨"; } 2>/dev/null || true; exit 130' INT TERM HUP

if (( HELD )); then
  JOB="$SRC"
else
  # 1) Snapshot the project right away (instant clone on APFS).
  echo "== 프로젝트 복사"
  cp -cR "$SRC" "$JOB" 2>/dev/null || { rm -rf "$JOB"; cp -R "$SRC" "$JOB"; }
  # 2) One build at a time.
  build_lock "앱 확인 중"
fi

# 3) Read the app from the project.
SETTINGS=$(xcodebuild -showBuildSettings -project "$JOB/Unity-iPhone.xcodeproj" -target Unity-iPhone -configuration Release 2>/dev/null) || true
BUNDLE=$(print -r -- "$SETTINGS" | awk -F' = ' '/^ *PRODUCT_BUNDLE_IDENTIFIER = /{print $2; exit}')
APPVER=$(/usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" "$JOB/Info.plist" 2>/dev/null || true)
[[ -n "$BUNDLE" ]] || { fail "Xcode 프로젝트에서 번들 ID 를 읽지 못했습니다."; exit 1; }
if [[ -z "$TEAM" ]]; then
  TEAM=$(print -r -- "$SETTINGS" | awk -F' = ' '/^ *DEVELOPMENT_TEAM = / && !t {t=$2} END{print t}'); TEAM_FROM="Player Settings"
fi
if [[ -z "$TEAM" ]]; then TEAM=${ASC_TEAM_ID:-}; TEAM_FROM="App Store Connect 키"; fi
if [[ -z "$TEAM" ]]; then
  TEAMS=(${(fu)"$(security find-identity -v -p codesigning "$KC" 2>/dev/null | sed -n 's/.*"Apple Distribution: .*(\([A-Z0-9]\{10\}\))"$/\1/p')"})
  if (( ${#TEAMS} == 1 )); then TEAM=${TEAMS[1]}; TEAM_FROM="배포 인증서"; fi
fi
[[ -n "$TEAM" ]] || { fail "Apple 팀을 정하지 못했습니다. Player Settings › iOS › Signing Team ID 를 넣고 커밋하세요."; exit 2; }
echo "== Apple 팀 $TEAM ($TEAM_FROM)"
(( HELD )) || build_lock_label "$BUNDLE"
OUT="$ROOT/$BUNDLE"; LOG="$LOGROOT/$BUNDLE"; mkdir -p "$OUT" "$LOG"
echo "== 앱 $BUNDLE ${APPVER:+(버전 $APPVER)}"

# Build number: max(App Store Connect + 1, last local + 1) so back-to-back builds don't collide.
COUNTED=0
if [[ -z "$BUILD" ]]; then
  COUNTED=1
  BUILD=$(zsh "$BIN/asc_builds.sh" next "$BUNDLE")
  last=$(cat "$OUT/last_build" 2>/dev/null || echo 0)
  (( last + 1 > BUILD )) && BUILD=$((last + 1))
  # Numbers are counted per bundle ID, kept files per game: another bundle ID of this game may have used the number.
  while [[ -n "$KEEP" && -e "$KEEP-$BUILD.ipa" ]]; do BUILD=$((BUILD + 1)); done
fi
echo "== 빌드 번호 $BUILD"

# Fixed work path per app (keeps Xcode's build cache between builds).
if (( HELD )); then WORK="$SRC"; else WORK="$OUT/xcode"; rm -rf "$WORK"; mv "$JOB" "$WORK"; fi

AUTH=(-allowProvisioningUpdates -authenticationKeyPath "$ASC_KEY_PATH" -authenticationKeyID "$ASC_KEY_ID" -authenticationKeyIssuerID "$ASC_ISSUER_ID")

echo "== 키체인 열기"
security unlock-keychain -p "$(cat "$KCPW")" "$KC"
security set-keychain-settings -t 7200 "$KC"
KC_FIRST=1; keychain_order first

cd "$WORK"
# CocoaPods: a Mac Unity build runs pod install and links Pods_*; then the workspace must be built.
if [[ ! -d Unity-iPhone.xcworkspace ]] && grep -q "^ *pod " Podfile 2>/dev/null; then
  echo "== CocoaPods 설치"; pod install --repo-update > "$LOG/pod.log" 2>&1 || { tail -20 "$LOG/pod.log"; explain pod "$LOG/pod.log"; exit 1; }
fi
if [[ -d Unity-iPhone.xcworkspace ]]; then
  [[ -d Pods ]] || { echo "== CocoaPods 설치"; pod install > "$LOG/pod.log" 2>&1 || { tail -20 "$LOG/pod.log"; explain pod "$LOG/pod.log"; exit 1; }; }
  PROJ=(-workspace Unity-iPhone.xcworkspace)
else
  PROJ=(-project Unity-iPhone.xcodeproj)
fi
echo "== 패키지 받기"
xcodebuild -resolvePackageDependencies "${PROJ[@]}" -scheme Unity-iPhone > "$LOG/resolve.log" 2>&1 \
  || { tail -20 "$LOG/resolve.log"; explain xcode "$LOG/resolve.log"; exit 1; }

echo "== 아카이브 (약 5분)"
ARC="$OUT/app.xcarchive"
archive() {
  rm -rf "$ARC"
  xcodebuild archive "${PROJ[@]}" -scheme Unity-iPhone -configuration Release \
    -destination generic/platform=iOS -archivePath "$ARC" \
    CURRENT_PROJECT_VERSION="$BUILD" DEVELOPMENT_TEAM="$TEAM" CODE_SIGN_STYLE=Automatic \
    OTHER_CODE_SIGN_FLAGS="--keychain $KC" "${AUTH[@]}" > "$LOG/archive.log" 2>&1
}
# Xcode's ibtool can crash while starting (Xcode 26.3, SIGSEGV in CoreSimulator): the step fails without any error text.
ibtool_crashed() { grep -qE "^Command Compile(XIB|Storyboard) failed" "$LOG/archive.log" && ! grep -qE "error:|errSec" "$LOG/archive.log"; }
# What failed: the step, what it printed (its command lines are indented), then every error line.
archive_errors() {
  { awk '!NF {b=""; next} /^Command .* failed/ {printf "%s%s\n", b, $0; b=""; next} !/^    / {b = b $0 "\n"}' "$LOG/archive.log"
    grep -E "error:|errSec" "$LOG/archive.log" || true; } | awk '!seen[$0]++ && ++n <= 30' | cut -c1-400 || true
}
if ! archive; then
  if ibtool_crashed; then
    archive_errors; cp "$LOG/archive.log" "$LOG/archive-crashed.log"
    echo "== 아카이브 다시 시도 (Xcode 의 화면 파일 변환 도구가 멈춤)"
    archive || { archive_errors; explain xcode "$LOG/archive.log"; exit 1; }
  else
    archive_errors; explain xcode "$LOG/archive.log"; exit 1
  fi
fi

step export
echo "== 내보내기"
EXP="$OUT/ExportOptions.plist"
cp "$BIN/ExportOptions.plist" "$EXP"
/usr/libexec/PlistBuddy -c "Add :teamID string $TEAM" "$EXP"
rm -rf "$OUT/ipa"
xcodebuild -exportArchive -archivePath "$ARC" -exportPath "$OUT/ipa" \
  -exportOptionsPlist "$EXP" "${AUTH[@]}" > "$LOG/export.log" 2>&1 \
  || { tail -20 "$LOG/export.log"; explain xcode "$LOG/export.log"; exit 1; }
IPA=$(ls "$OUT"/ipa/*.ipa)
V=$(/usr/libexec/PlistBuddy -c "Print :ApplicationProperties:CFBundleVersion" "$ARC/Info.plist")
[[ "$V" == "$BUILD" ]] || { fail "앱의 빌드 번호가 $V 로, 정한 번호 $BUILD 와 다릅니다. 빌드 번호를 바꾸는 코드가 있는지 확인하세요."; exit 1; }
if [[ -n "$KEEP" ]]; then
  mkdir -p "${KEEP:h}"; rm -f "$KEEP-$V.ipa" "$KEEP-$V.ipa.info"
  cp -c "$IPA" "$KEEP-$V.ipa" 2>/dev/null || cp "$IPA" "$KEEP-$V.ipa"
  IPA="$KEEP-$V.ipa"
fi
echo "== IPA: $IPA ($(du -h "$IPA" | cut -f1), 빌드 $V)"
# Every file made here keeps its own number, uploaded or not. Not for a number given by hand: the next one would go on from there.
if (( COUNTED )); then echo "$BUILD" > "$OUT/last_build"; fi
if [[ -n "$KEEP" ]]; then zsh "$BIN/files.sh" add "$IPA" "version=$APPVER" "app=$BUNDLE" "commit=$COMMITTED"; fi

if (( UPLOAD )); then
  zsh "$BIN/files.sh" upload "$IPA"
else
  echo "== 업로드 생략 (--upload 로 올림)"
fi
echo "== 완료"
