# Progress and failure marks for the 원격 빌드 window. Source it, then: step <key>; fail <line...>; explain <mode> <log>
# Marks are printed only when the window asks for them (TB_MARKS=1), so an older window and a terminal see plain lines only.
#   @@step prepare|unity|archive|export|upload   the build moved on to this step
#   @@step wait|install                          time that says nothing about this build (another build, first Unity install)
#   @@made <path>                                the built file, once it is complete
#   @@fail                                       followed by one or more "@@why <line>"
# The window keeps the first @@fail: the script closest to the problem speaks first, its callers add only the general line.
REPORT_DIR="${${(%):-%x}:A:h}"
mark() { [[ "$TB_MARKS" == 1 ]] && print -r -- "@@$1"; return 0; }
step() { mark "step $1"; }
# The game's own upload keys, unless the caller already chose some.
game_keys() { # game
  local k="$HOME/.truebase/keys/$1"
  [[ -z "$ASC_ENV" && -f "$k/asc.env" ]] && export ASC_ENV="$k/asc.env"
  [[ -z "$PLAY_KEY" && -f "$k/play.json" ]] && export PLAY_KEY="$k/play.json"
  return 0
}
fail() { # line... -> stderr, so it also gets out of $(...)
  local l
  if [[ "$TB_MARKS" == 1 ]]; then
    print -r -- "@@fail" >&2
    for l in "$@"; do print -r -- "@@why $l" >&2; done
  fi
  for l in "$@"; do print -r -- "== $l" >&2; done
  return 0
}
explain() { # mode log [extra] -> fail with what why.py finds in the log
  local out; local -a found
  out=$(/usr/bin/python3 -I "$REPORT_DIR/why.py" "$@" 2>/dev/null) || out=""
  found=("${(@f)out}")
  if [[ -z "$out" ]]; then fail "원인을 찾지 못했습니다." "맥의 기록 파일: $2"; else fail "${(@)found}"; fi
}
