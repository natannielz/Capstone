#!/usr/bin/env bash
# Runs one test class the way the Linux services run: as an unprivileged transient user inside a
# systemd unit with a delegated cgroup. Needs root (systemd-run). Usage:
#   run-linux-class.sh <backend-dir> <dotnet-executable> <env-file> <ExactClassName>
set -uo pipefail
BACKEND=${1:?backend dir}; DOTNET=${2:?dotnet}; ENVFILE=${3:?env file}; CLASS=${4:?class}
echo "== $(date -u +%FT%TZ) $(uname -sr) $CLASS"
# MemoryMax/TasksMax bound the whole test run so a confinement bug cannot exhaust the host.
systemd-run --quiet --wait --pipe --collect -p DynamicUser=yes -p User=unittoko-test -p StateDirectory=unittoko-test \
  -p "Delegate=memory pids" -p DelegateSubgroup=app -p MemoryMax=4G -p MemorySwapMax=0 -p TasksMax=512 -p CPUQuota=400% \
  -p RuntimeMaxSec=900 -p WorkingDirectory="$BACKEND" -p EnvironmentFile="$ENVFILE" \
  -E DOTNET_ROOT="$(dirname "$DOTNET")" -E DOTNET_CLI_TELEMETRY_OPTOUT=1 -E DOTNET_NOLOGO=1 \
  -E HOME=/var/lib/private/unittoko-test -E UNITTOKO_EVIDENCE_TEST_PARENT=/var/lib/private/unittoko-test \
  "$DOTNET" test tests/UnitToko.Tests --no-build --nologo --filter "FullyQualifiedName~$CLASS" \
  --results-directory /var/lib/private/unittoko-test/results --logger "console;verbosity=normal" 2>&1 | grep -vE '^\s*$' | tail -120
exit "${PIPESTATUS[0]}"
