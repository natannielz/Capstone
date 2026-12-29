#!/usr/bin/env bash
# Installs the pinned helper assets listed in assets.json (Python, OCR and PDF wheels, models, ffmpeg) and prints the
# configuration lines that pin them. Downloads nothing that is not in assets.json, verifies size and SHA-256 before
# unpacking, installs without dependency resolution or compilation, and writes no .pyc. Any mismatch stops the run.
#
#   provision-assets.sh [--dest DIR] [--assets FILE] install
#   provision-assets.sh [--dest DIR] pins ocr    PREFIX --helper local_ocr.py
#   provision-assets.sh [--dest DIR] pins raster PREFIX --helper pdf_preprocess.py
#   provision-assets.sh [--dest DIR] pins video  PREFIX
#   provision-assets.sh pins linux PREFIX --dotnet /opt/unittoko/dotnet/dotnet --launcher /opt/unittoko/confine/UnitToko.Confine.dll
# PREFIX is the environment-variable prefix of the section, e.g. Evidence__SupplierDocumentOcr__Engine.
# Needs python3 (only to read assets.json), curl, tar, xz, sha256sum; `gh` plus GH_TOKEN for the in-repository tesserocr wheel.
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
dest=/opt/unittoko/assets
manifest=$here/assets.json
fail() { echo "provision-assets: $*" >&2; exit 1; }

while [ $# -gt 0 ]; do
  case $1 in
    --dest) dest=${2:?}; shift 2 ;;
    --assets) manifest=${2:?}; shift 2 ;;
    *) break ;;
  esac
done
command=${1:-install}; [ $# -gt 0 ] && shift

rows() {
  python3 -I - "$manifest" <<'PY'
import json, sys
for a in json.load(open(sys.argv[1]))["assets"]:
    source = a.get("url") or "gh:%s:%s:%s" % (a["githubRun"], a["artifact"], a["file"])
    print("\t".join([a["name"], a["install"], a["to"], source, str(a.get("size") or "-"), a["sha256"], a.get("keepWheelIn") or "-"]))
    # A verify row reuses the columns: marker, path below the destination, sha256.
    for check in a.get("verify", []):
        print("\t".join(["@verify", check["path"], check["sha256"], "-", "-", "-", "-"]))
PY
}

fetch() { # name source size sha256 -> file in $work
  local file=$work/$1
  case $2 in
    gh:*)
      local run artifact wheel repo
      IFS=: read -r _ run artifact wheel <<<"$2"
      repo=${GITHUB_REPOSITORY:-$(gh repo view --json nameWithOwner -q .nameWithOwner)}
      gh run download "$run" -R "$repo" -n "$artifact" -D "$work/$1.d"
      mv "$work/$1.d/$wheel" "$file" ;;
    *) curl -fsSL --proto '=https' --tlsv1.2 "$2" -o "$file" ;;
  esac
  local actual; actual=$(stat -c %s "$file")
  { [ "$3" = "-" ] || [ "$actual" = "$3" ]; } || fail "size mismatch for $1 (got $actual)"
  echo "$4  $file" | sha256sum -c --quiet - || fail "sha256 mismatch for $1"
  echo "ok $1 size=$actual sha256=$4"
}

install_all() {
  [ -z "$(ls -A "$dest" 2>/dev/null || true)" ] || fail "$dest is not empty; provision into a new directory"
  work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
  mkdir -p "$dest"
  local py=$dest/python/bin/python3.12
  local name install to source size sha keep
  while IFS=$'\t' read -r name install to source size sha keep; do
    if [ "$name" = "@verify" ]; then
      echo "$to  $dest/$install" | sha256sum -c --quiet - || fail "sha256 mismatch for $install"
      echo "ok $install"; continue
    fi
    fetch "$name" "$source" "$size" "$sha"
    case $install in
      tar-gz) tar -xzf "$work/$name" -C "$dest/$to" ;;
      tar-xz-strip1) mkdir -p "$dest/$to"; tar -xJf "$work/$name" -C "$dest/$to" --strip-components=1 ;;
      wheel)
        [ -x "$py" ] || fail "python must be listed before the first wheel"
        mkdir -p "$dest/$to"
        PYTHONDONTWRITEBYTECODE=1 "$py" -I -m zipfile -e "$work/$name" "$dest/$to"
        [ "$keep" = "-" ] || { mkdir -p "$dest/$keep"; install -m 0644 "$work/$name" "$dest/$keep/$(basename "$source")"; } ;;
      file) install -D -m 0644 "$work/$name" "$dest/$to" ;;
      *) fail "unknown install kind $install" ;;
    esac
  done < <(rows)
  chmod -R a+rX,go-w "$dest"
  [ "$(id -u)" != 0 ] || chown -R root:root "$dest"
  echo "provisioned $dest"
}

# Prints PREFIX__Files__N__Path / __Sha256 for every path on stdin.
pin_lines() {
  local index=0 file
  while IFS= read -r file; do
    printf '%s__Files__%d__Path=%s\n%s__Files__%d__Sha256=%s\n' "$1" "$index" "$file" "$1" "$index" "$(sha256sum "$file" | cut -d' ' -f1)"
    index=$((index + 1))
  done
}

pins() {
  local kind=${1:?kind} prefix=${2:?prefix}; shift 2
  local helper="" dotnet="" launcher=""
  while [ $# -gt 0 ]; do
    case $1 in
      --helper) helper=${2:?}; shift 2 ;;
      --dotnet) dotnet=${2:?}; shift 2 ;;
      --launcher) launcher=${2:?}; shift 2 ;;
      *) fail "unknown option $1" ;;
    esac
  done
  local py=$dest/python/bin/python3.12 lib=$dest/python/lib/python3.12
  case $kind in
    ocr)
      [ -f "$helper" ] || fail "--helper local_ocr.py is required"
      printf '%s__PythonExecutable=%s\n%s__HelperPath=%s\n%s__PackageRoot=%s\n%s__PillowRoot=%s\n%s__ModelRoot=%s\n' \
        "$prefix" "$py" "$prefix" "$helper" "$prefix" "$dest/ocr-packages" "$prefix" "$dest/pillow" "$prefix" "$dest/models"
      { echo "$py"; echo "$helper"; echo "$dest/models/eng.traineddata"; echo "$dest/models/ind.traineddata"
        # Same rule as the application: .py, .pyc, .so and .so.* under both package roots.
        find "$dest/ocr-packages" "$dest/pillow" -type f \( -name '*.py' -o -name '*.pyc' -o -name '*.so' -o -name '*.so.*' \)
      } | LC_ALL=C sort | pin_lines "$prefix" ;;
    raster)
      [ -f "$helper" ] || fail "--helper pdf_preprocess.py is required"
      local wheel; wheel=$(find "$dest/pdfium" -maxdepth 1 -name 'pypdfium2-*.whl')
      printf '%s__PythonExecutable=%s\n%s__HelperPath=%s\n%s__PackageRoot=%s\n%s__PillowRoot=%s\n%s__WheelPath=%s\n' \
        "$prefix" "$py" "$prefix" "$helper" "$prefix" "$dest/pdfium/packages" "$prefix" "$dest/pillow" "$prefix" "$wheel"
      { echo "$py"; echo "$helper"; echo "$wheel"
        # Interpreter, stdlib without site-packages and build config, the application roots and wheel-bundled libraries.
        find "$lib" -type f -not -path "$lib/site-packages/*" -not -path "$lib/config-3.12-x86_64-linux-gnu/*"
        find "$dest/pdfium/packages" "$dest/pillow/PIL" -type f
        for extra in pillow.libs defusedxml; do [ ! -d "$dest/pillow/$extra" ] || find "$dest/pillow/$extra" -type f; done
      } | LC_ALL=C sort | pin_lines "$prefix" ;;
    video)
      printf '%s__FfprobeExecutable=%s\n%s__FfprobeSha256=%s\n%s__FfmpegExecutable=%s\n%s__FfmpegSha256=%s\n' \
        "$prefix" "$dest/video/bin/ffprobe" "$prefix" "$(sha256sum "$dest/video/bin/ffprobe" | cut -d' ' -f1)" \
        "$prefix" "$dest/video/bin/ffmpeg" "$prefix" "$(sha256sum "$dest/video/bin/ffmpeg" | cut -d' ' -f1)" ;;
    linux)
      if ! { [ -x "$dotnet" ] && [ -f "$launcher" ]; }; then fail "--dotnet and --launcher are required"; fi
      printf '%s__DotnetExecutable=%s\n%s__LauncherPath=%s\n' "$prefix" "$dotnet" "$prefix" "$launcher"
      { echo "$dotnet"; echo "$launcher"
        for side in "${launcher%.dll}.runtimeconfig.json" "${launcher%.dll}.deps.json"; do [ ! -f "$side" ] || echo "$side"; done
      } | pin_lines "$prefix" ;;
    *) fail "unknown pins kind $kind" ;;
  esac
}

case $command in
  install) install_all ;;
  pins) pins "$@" ;;
  *) fail "unknown command $command" ;;
esac
