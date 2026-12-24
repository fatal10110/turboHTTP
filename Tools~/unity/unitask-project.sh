# shellcheck shell=bash
# The UniTask step of the throwaway Unity test projects (#311, #1644), shared by run-tests.sh, run-device-tests.sh and
# the player builds (test-player-project.sh). Sourced, not run. The pin and its checks are Tools~/ci/unitask_pin.py.
# The caller sets repo, and before unitask_install also cache and topath.
# The caller's variables:
# shellcheck disable=SC2154

# Sets unitask_url and unitask_lock_args; no UniTask until unitask_install says otherwise.
unitask_url=""; unitask_lock_args=()

# Points com.cysharp.unitask of the manifest $3 at the pin, or removes it, so a project reused without the flag never
# compiles the adapters. $1 = script name, $2 = 0 (without), git (--with-unitask) or local (--with-unitask=local:
# a copy of fetch's verified checkout, next to the test project, as a file: package).
unitask_install() {
  local src copy
  unitask_url=""; unitask_lock_args=()
  case "$2" in
    git) unitask_url="$(python3 "$repo/Tools~/ci/unitask_pin.py" url)" ;;
    local)
      src="$(python3 "$repo/Tools~/ci/unitask_pin.py" fetch)" || { echo "$1: UniTask fetch failed" >&2; exit 2; }
      copy="$cache/unitask-$(python3 "$repo/Tools~/ci/unitask_pin.py" sha)"
      rsync -a --delete "$src/" "$copy/"
      unitask_url="file:$(topath "$copy")"
      unitask_lock_args=("$unitask_url") ;;
  esac
  python3 "$repo/Tools~/ci/unitask_pin.py" set-manifest "$3" "$unitask_url"
}

# After the editor ran: fails (2) unless the project $2 resolved the pinned commit. $1 = script name, $3 = Unity log.
# Passes without UniTask.
unitask_check_lock() {
  [ -n "$unitask_url" ] || return 0
  if python3 "$repo/Tools~/ci/unitask_pin.py" check-lock "$2/Packages/packages-lock.json" \
      ${unitask_lock_args[@]+"${unitask_lock_args[@]}"}; then
    return 0
  fi
  echo "$1: com.cysharp.unitask did not resolve to the pinned commit; see $3" >&2
  if grep -q "No 'git' executable" "$3" 2>/dev/null; then
    echo "$1: Unity found no git on the editor host; install Git there, or pass --with-unitask=local" >&2
  fi
  return 2
}

# Marks a built player's folder $1 as built with UniTask (the pinned commit): its runner then requires that a
# UniTask adapter test ran (unitask_pin.py check-results).
unitask_mark_player() {
  [ -n "$unitask_url" ] || return 0
  python3 "$repo/Tools~/ci/unitask_pin.py" sha > "$1/turbohttp-unitask"
}
