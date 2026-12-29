# Why a build failed, read from a log. Usage: why.py unity|xcode|pod|altool|git|play <log> [exit code | HTTP status]
# Prints up to MAX lines for the person who built. State what happened, not whose fault it is.
# When nothing matches it says so and shows the last error lines rather than guess.
import json
import re
import sys

MAX = 6
WIDTH = 600


def uniq(lines):
    seen, out = set(), []
    for line in lines:
        line = re.sub(r"\x1b\[[0-9;]*m", "", line).strip()
        if line and line not in seen:
            seen.add(line)
            out.append(line)
    return out


def last(lines):
    """Nothing known matched."""
    return ["원인을 찾지 못했습니다. 맥의 마지막 기록입니다."] + lines + [f"맥의 기록 파일: {sys.argv[2]}"]


def find(lines, pattern):
    rx = re.compile(pattern)
    return [l for l in lines if rx.search(l)]


def more(lines, title):
    """title with the count, then as many lines as fit."""
    lines = uniq(lines)
    head = f"{title} {len(lines)}개" if len(lines) > 1 else title
    rest = len(lines) - (MAX - 1)
    if rest > 0:
        return [head] + lines[:MAX - 2] + [f"그 밖에 {rest + 1}개"]
    return [head] + lines


def block(lines, start, stop=r"^\s*$", limit=5):
    """Lines after the first match of start, until stop."""
    for i, line in enumerate(lines):
        if re.search(start, line):
            out = []
            for l in lines[i + 1:]:
                if re.search(stop, l) and out:
                    break
                if l.strip():
                    out.append(l)
                if len(out) == limit:
                    break
            return out
    return []


STACK = r"^\s*$|^\s+at |^[\w.`<>+]+:[\w.<>`]+ ?\(|^\(Filename:|^UnityE|^Unloading |^\[|^##utp"
DISK = r"No space left on device|Disk full"
OFFLINE = r"Could(n't| not) resolve host|network connection was lost|Internet connection appears to be offline|Connection timed out|Operation timed out|Failed to connect to"
NOISE = r"\[Licensing::|LogAssemblyErrors|\[usbmuxd\]|FMOD|ErrorPause|\b0 [Ee]rrors?\b|errors=0|^UnityE|^\s+at |\.cs$|^\s*[\d.]+ [kmg]b\t"
# Messages Unity gives when another step printed the real cause.
VAGUE = r"Incremental Player build failed|Gradle build failed|Player build failed|^\d+ errors?$|CommandInvokationFailure"


def offline(lines):
    return ["맥이 인터넷에 연결하지 못했습니다."] + uniq(find(lines, OFFLINE))[:1]


def common(lines):
    if find(lines, DISK):
        return ["맥의 저장 공간이 부족합니다."]
    return None


def messages(lines, start):
    """Exception text without its stack trace. The text may run over several lines."""
    out = []
    for i, line in enumerate(lines):
        m = re.search(start, line)
        if not m:
            continue
        text = [m.group(1)]
        for l in lines[i + 1:i + 5]:
            if re.search(STACK, l):
                break
            text.append(l.strip())
        out.append(" ".join(text))
    return uniq(out)


def logged(lines):
    """What the build code wrote with Debug.LogError: the text above the stack trace, newest last."""
    out = []
    for i, line in enumerate(lines):
        if not re.match(r"UnityEngine\.Debug:Log(Error|Exception)(Format)? ?\(", line):
            continue
        top = i
        while top > 0 and lines[top].startswith("UnityEngine."):
            top -= 1
        text = []
        while top >= 0 and lines[top].strip() and len(text) < 3 and not re.search(r"^\(Filename:|\(at .+:\d+\)$", lines[top]):
            text.insert(0, lines[top].strip())
            top -= 1
        if text:
            out.append(" ".join(text))
    return uniq(out)


def unity(lines, code):
    if code == 2:
        return logged(lines)[-3:] or ["Android 서명 파일이 없습니다."]
    if find(lines, r"No valid Unity Editor license|License is not active|Failed to activate.*license|No ULF license found and"):
        return ["맥의 유니티 라이선스가 유효하지 않습니다. 맥에서 Unity Hub 로그인을 확인하세요."]
    if find(lines, r"another Unity instance is running with this project open"):
        return ["맥에서 같은 프로젝트를 다른 유니티가 열고 있습니다."]
    compile_errors = find(lines, r"\.cs\(\d+,\d+\): error \w+:")
    if compile_errors:
        return more(compile_errors, "코드 컴파일 오류")
    packages = block(lines, r"An error occurred while resolving packages", STACK + r"|^Exiting ")
    if packages:
        return ["패키지를 받지 못했습니다."] + uniq(packages)[:MAX - 1]
    if find(lines, r"executeMethod (class|method) .* could not be found"):
        found = find(lines, r"executeMethod (class|method) .* could not be found")
        return ["이 브랜치에 빌드 함수가 없습니다."] + uniq(found)[:1]
    refused = [m for m in messages(lines, r"BuildFailedException: (.+)") if not re.search(VAGUE, m)]
    if refused:
        return refused[:MAX]
    gradle = block(lines, r"What went wrong:", r"^\s*\* Try|^\s*$")
    if gradle:
        return ["Android 빌드 도구(Gradle) 오류"] + uniq(gradle)[:MAX - 1]
    shaders = find(lines, r"Shader error in '")
    if shaders:
        return more(shaders, "셰이더 오류")
    native = find(lines, r"(^|\s)(fatal )?error: |Undefined symbols? for|undefined symbol")
    if native:
        return more(native, "네이티브 코드 오류")
    if find(lines, r"threw exception"):
        thrown = messages(lines, r"^((?:\w+\.)*\w*Exception: .+)")
        return ["빌드 함수가 오류로 멈췄습니다."] + thrown[-1:]
    if code > 128:
        return [f"유니티가 도중에 꺼졌습니다(신호 {code - 128}). 다시 빌드해 보세요."]
    if logged(lines):
        return logged(lines)[-3:]
    rest = [l for l in find(lines, r"[Ee]rror|Exception|[Ff]ailed") if not re.search(NOISE, l)]
    return last(uniq(rest)[-4:])


SIGNING = r"provisioning profile|[Pp]rofile|signing certificate|No Accounts|Signing for|errSec|[Ee]ntitlement|codesign|User interaction is not allowed"


def xcode(lines, code):
    if find(lines, r"errSecInternalComponent|User interaction is not allowed"):
        return ["맥에서 서명 키를 열지 못했습니다. Apple 배포 인증서를 다시 가져오세요."]
    errors = uniq(re.sub(r"^.*?\.xcodeproj: error: ", "", l) for l in find(lines, r"(^|[\s:])(fatal )?error: "))
    # An error at a place in a source file is about the code, whatever the file or the symbol is called.
    signing = [l for l in find(errors, SIGNING) if not re.search(r":\d+(:\d+)?: (fatal )?error: ", l)]
    if signing:
        return more([re.sub(r"^error: ", "", l) for l in signing], "앱 서명 오류")
    if find(lines, r"^Command Compile(XIB|Storyboard) failed") and not errors:
        return ["맥의 Xcode 화면 파일 변환 도구가 멈췄습니다. 다시 빌드해 보세요."]
    symbols = block(lines, r"Undefined symbols? for|^Undefined symbols", r"^ld: |^clang: ")
    if symbols:
        return ["연결되지 않은 네이티브 함수"] + uniq(symbols)[:MAX - 1]
    known = [l for l in errors if "Could not resolve package dependencies" not in l]
    if known:
        return more(known, "Xcode 오류")
    if find(lines, OFFLINE):
        return offline(lines)
    if errors:
        return more(errors, "Xcode 오류")
    rest = find(lines, r"^Command .* failed|\*\* .* FAILED \*\*") + block(lines, r"The following build commands failed", r"^\(")
    return last(uniq(rest)[-4:])


def pod(lines, code):
    said = find(lines, r"^\[!\]")
    if find(said or lines, OFFLINE):
        return offline(lines)
    if said:
        return more([l.replace("[!] ", "") for l in said], "CocoaPods 오류")
    return last(uniq(lines)[-4:])


def altool(lines, code):
    said = uniq(find(lines, r"[Ee]rror|ERROR|ITMS-"))
    if find(said, r"\(40[13]\)|(status|HTTP|code)\D{0,10}40[13]\b|NOT_AUTHORIZED|[Uu]nable to authenticate|[Aa]uthentication (failed|credentials)|FORBIDDEN"):
        return ["App Store Connect 키로 올릴 권한이 없습니다. 앱 관리 이상의 역할로 만든 키인지 확인하세요."] + said[:2]
    if find(lines, OFFLINE) and not find(said, r"ITMS-|Validation failed|\(4\d\d\)"):
        return offline(lines)
    if said:
        return more(said, "App Store Connect 가 거절했습니다")
    return last(uniq(lines)[-4:])


def git(lines, code):
    said = uniq(find(lines, r"fatal:|error:|remote:|[Pp]ermission denied"))
    if find(lines, OFFLINE):
        return ["맥이 깃허브에 연결하지 못했습니다."] + said[:2]
    if find(lines, r"Object does not exist on the server|smudge filter lfs failed"):
        return ["Git LFS 파일이 깃허브에 올라가 있지 않습니다."] + said[:3]
    if find(lines, r"Repository not found|could not read Username|Authentication failed|[Pp]ermission denied|The requested URL returned error: 40"):
        return ["맥의 깃허브 로그인으로 이 저장소를 받을 수 없습니다. 그 계정에 저장소 권한이 있는지 확인하세요."] + said[:2]
    return last((said or uniq(lines))[-4:])


def play(lines, code):
    raw = "\n".join(lines)
    try:
        said = json.loads(raw)["error"]["message"]
    except (ValueError, KeyError, TypeError):
        said = " ".join(raw.split())
    said = [said] if said else [f"HTTP {code}"]
    low = said[0].lower()
    if code == 0:
        return ["맥이 Google Play 에 연결하지 못했습니다."]
    if "already been used" in low:
        return ["이 버전 번호는 이미 Google Play 에 올라가 있습니다. 다시 빌드하면 다음 번호를 씁니다."] + said
    if "wrong key" in low or "signed with" in low or "signing certificate" in low:
        return ["Google Play 에 등록된 업로드 키와 다른 키로 서명했습니다. Android 서명을 확인하세요."] + said
    if "in review" in low or "changesinreview" in low:
        return ["Google Play 에서 심사 중인 변경이 있어 올리지 않았습니다. 심사가 끝난 뒤 「파일」 탭에서 올리세요."] + said
    if "ad_id" in low or "advertising id" in low:
        return ["빌드의 광고 ID 권한과 Play Console 「광고 ID 신고」가 맞지 않습니다."] + said
    # Play answers 403 for a broken file too, so the status alone does not mean the key.
    if code == 401 or code == 403 and re.search(r"permission|caller|not authorized|access", low):
        return ["서비스 계정에 권한이 없습니다. Play Console 의 「사용자 및 권한」에서 출시 권한을 주세요. 반영까지 수십 분 걸릴 수 있습니다."] + said
    if code == 404:
        return ["Play Console 에 이 패키지 이름의 앱이 없습니다."] + said
    return ["Google Play 가 거절했습니다."] + said


MODES = {"unity": unity, "xcode": xcode, "pod": pod, "altool": altool, "git": git, "play": play}


def main():
    mode, path = sys.argv[1], sys.argv[2]
    code = int(sys.argv[3]) if len(sys.argv) > 3 else 1
    with open(path, encoding="utf-8", errors="replace") as f:
        lines = f.read().splitlines()
    why = common(lines) or MODES[mode](lines, code)
    out = [w if len(w) <= WIDTH else w[:WIDTH] + "…" for w in why[:MAX]]
    sys.stdout.buffer.write(("\n".join(out) + "\n").encode("utf-8"))


main()
