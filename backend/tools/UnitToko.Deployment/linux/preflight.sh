#!/usr/bin/env bash
# Read-only host check before the Linux services start: the counterpart of Test-WindowsDeployment.ps1. Checks x64,
# cgroup v2 with memory and pids, the pinned .NET runtime, every private store root, and every configured helper pin.
# Prints names only, never values from the environment files. Exit 0 only when every check passes.
#   preflight.sh [--service-user unittoko] [--dotnet /opt/unittoko/dotnet/dotnet] [--minimum-runtime 10.0.16] [--env /etc/unittoko/api.env]...
# shellcheck disable=SC2317  # check() runs these functions indirectly
set -uo pipefail

user=unittoko dotnet=/opt/unittoko/dotnet/dotnet minimum=10.0.16 envs=()
while [ $# -gt 0 ]; do
  case $1 in
    --service-user) user=${2:?}; shift 2 ;;
    --dotnet) dotnet=${2:?}; shift 2 ;;
    --minimum-runtime) minimum=${2:?}; shift 2 ;;
    --env) envs+=("${2:?}"); shift 2 ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
done
[ ${#envs[@]} -gt 0 ] || envs=(/etc/unittoko/api.env /etc/unittoko/worker.env)

failed=0
check() { # name, then a command whose success is the pass
  local name=$1; shift
  if "$@" > /dev/null 2>&1; then echo "ok   $name"; else echo "FAIL $name"; failed=1; fi
}

x64() { [ "$(uname -m)" = x86_64 ]; }
cgroup2_with_limits() {
  [ "$(stat -fc %T /sys/fs/cgroup)" = cgroup2fs ] && grep -qw memory /sys/fs/cgroup/cgroup.controllers && grep -qw pids /sys/fs/cgroup/cgroup.controllers
}
runtime_current() {
  local version; version=$("$dotnet" --list-runtimes | awk '$1 == "Microsoft.AspNetCore.App" { print $2 }' | sort -V | tail -1)
  [ -n "$version" ] && [ "$(printf '%s\n%s\n' "$minimum" "$version" | sort -V | head -1)" = "$minimum" ]
}
# The helper seccomp filter blocks ptrace itself; Yama >= 1 also keeps same-uid processes from attaching to the service.
ptrace_restricted() {
  local scope; scope=$(cat /proc/sys/kernel/yama/ptrace_scope) && [[ $scope =~ ^[0-9]+$ ]] && [ "$scope" -ge 1 ]
}

# Mirrors the application's own rules for a private root: absolute, ext4 or xfs, every ancestor a real directory owned by
# root or the service account and not group/world writable, the root itself owned by the service account with mode 0700.
store_root() {
  local root=$1 dir
  [[ $root == /* ]] && [ -d "$root" ] && [ ! -L "$root" ] || return 1
  case $(findmnt -no FSTYPE -T "$root") in ext4 | xfs) ;; *) return 1 ;; esac
  [ "$(stat -c '%U %a' "$root")" = "$user 700" ] || return 1
  dir=$(dirname "$root")
  while :; do
    [ -d "$dir" ] && [ ! -L "$dir" ] || return 1
    case $(stat -c %U "$dir") in root | "$user") ;; *) return 1 ;; esac
    local mode; mode=$(stat -c %a "$dir"); [ $(((8#$mode) & 8#022)) -eq 0 ] || return 1
    [ "$dir" = / ] && break
    dir=$(dirname "$dir")
  done
}

pin_matches() { [ -f "$1" ] && [ "$(sha256sum "$1" | cut -d' ' -f1)" = "$2" ]; }

check "x64 host" x64
check "cgroup v2 with memory and pids" cgroup2_with_limits
check "ASP.NET Core runtime >= $minimum" runtime_current
check "Yama ptrace_scope >= 1" ptrace_restricted
check "service account $user exists" id "$user"

for file in "${envs[@]}"; do
  if [ ! -r "$file" ]; then echo "FAIL $(basename "$file") readable"; failed=1; continue; fi
  declare -A env=()
  while IFS='=' read -r key value; do
    [[ $key =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] && env[$key]=$value
  done < <(grep -Ev '^\s*(#|$)' "$file")
  roots=0; pins=0
  for key in "${!env[@]}"; do
    case $key in
      Evidence__*__Root)
        roots=$((roots + 1)); check "$(basename "$file") $key" store_root "${env[$key]}" ;;
      *__Files__*__Path)
        pins=$((pins + 1)); sha=${env[${key%Path}Sha256]:-missing}
        check "$(basename "$file") $key" pin_matches "${env[$key]}" "$sha" ;;
      *__FfprobeSha256 | *__FfmpegSha256)
        pins=$((pins + 1)); check "$(basename "$file") $key" pin_matches "${env[${key%Sha256}Executable]:-}" "${env[$key]}" ;;
      *__ExecutableSha256)
        pins=$((pins + 1)); check "$(basename "$file") $key" pin_matches "${env[${key%ExecutableSha256}DotnetExecutable]:-}" "${env[$key]}" ;;
      *__AssemblySha256)
        pins=$((pins + 1)); check "$(basename "$file") $key" pin_matches "${env[${key%Sha256}Path]:-}" "${env[$key]}" ;;
    esac
  done
  echo "info $(basename "$file"): $roots store roots, $pins pins checked"
  unset env
done

[ $failed -eq 0 ] && echo "preflight passed" || echo "preflight FAILED"
exit $failed
