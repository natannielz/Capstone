#!/usr/bin/env bash
# Packages a verified commit for a Linux host (linux-x64, framework-dependent): API, worker, image decoder and the
# confining launcher, plus the helper scripts and these deployment tools, with a manifest of every file's SHA-256.
# Offline apart from the pinned NuGet restore. It starts, configures and installs nothing: the Linux counterpart of
# Publish-WindowsBundle.ps1.
#   publish.sh --source <checkout> --output <new directory outside the checkout> --commit <full commit sha>
set -euo pipefail

source_root="" output="" commit=""
while [ $# -gt 0 ]; do
  case $1 in
    --source) source_root=${2:?}; shift 2 ;;
    --output) output=${2:?}; shift 2 ;;
    --commit) commit=${2:?}; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
done
fail() { echo "unit_toko_deployment:$1" >&2; exit 1; }
if [ -z "$source_root" ] || [ -z "$output" ] || [ -z "$commit" ]; then fail "source_output_and_commit_required"; fi
source_root=$(cd "$source_root" && pwd)
case $(realpath -m "$output")/ in "$source_root"/*) fail "bundle_must_be_outside_source" ;; esac
[ ! -e "$output" ] || fail "new_bundle_directory_required"

cd "$source_root"
[ "$(git rev-parse --verify HEAD)" = "$commit" ] || fail "verified_commit_mismatch"
inputs=(backend/src backend/document-processing/local_ocr.py backend/document-processing/pdf_preprocess.py backend/global.json
  backend/Directory.Build.props backend/Directory.Build.targets backend/Directory.Packages.props backend/tools/UnitToko.Deployment)
# Only build inputs must match HEAD; unrelated edits elsewhere stay untouched.
[ -z "$(git diff --name-only HEAD -- "${inputs[@]}")" ] || fail "verified_build_inputs_required"
[ -z "$(git ls-files --others --exclude-standard -- "${inputs[@]}" | grep -Ev '(^|/)(bin|obj)/' || true)" ] || fail "untracked_build_input_rejected"

cd backend
sdk=$(python3 -I -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])')
[ "$(dotnet --version)" = "$sdk" ] || fail "pinned_sdk_required"

mkdir -p "$output/bundle"
bundle=$output/bundle
for component in api:UnitToko.Api worker:UnitToko.Worker image-decoder:UnitToko.ImageDecoder confine:UnitToko.Confine; do
  name=${component%%:*}; project=${component##*:}
  locked=(); [ ! -f "src/$project/packages.lock.json" ] || locked=(-p:RestoreLockedMode=true)
  dotnet publish "src/$project/$project.csproj" --configuration Release --runtime linux-x64 --self-contained false \
    -p:ContinuousIntegrationBuild=true -p:SourceRevisionId="$commit" --artifacts-path "$output/build-intermediates" \
    --output "$bundle/$name" "${locked[@]}" > /dev/null || fail "publish_failed_partial_bundle_retained"
done
mkdir -p "$bundle/deployment" "$bundle/native-helpers"
cp -r tools/UnitToko.Deployment/linux "$bundle/deployment/linux"
cp document-processing/local_ocr.py document-processing/pdf_preprocess.py "$bundle/native-helpers/"

python3 -I - "$bundle" "$commit" "$sdk" <<'PY'
import hashlib, json, os, sys
bundle, commit, sdk = sys.argv[1:4]
files = []
for folder, _, names in os.walk(bundle):
    for name in names:
        path = os.path.join(folder, name)
        with open(path, "rb") as stream:
            files.append({"path": os.path.relpath(path, bundle).replace(os.sep, "/"), "length": os.path.getsize(path), "sha256": hashlib.sha256(stream.read()).hexdigest()})
files.sort(key=lambda f: f["path"])
manifest = {"formatVersion": 1, "sourceCommit": commit, "sdk": sdk, "runtime": "linux-x64", "selfContained": False,
            "acceptance": "packaged_only_hosted_acceptance_pending", "files": files}
with open(os.path.join(bundle, "manifest.json"), "w") as out:
    json.dump(manifest, out, indent=2)
PY
echo "unit_toko_deployment:bundle_verified_hosted_acceptance_pending"
