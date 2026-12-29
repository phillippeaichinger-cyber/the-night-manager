#!/usr/bin/env bash
# Builds, tests and packs The Night Manager for both NINA versions. This is the one packaging script: the GitHub
# workflows (.github/workflows) and local builds run exactly this.
#
#   build/package.sh [live|dev] [output folder]
#
#   live (default)  the public plugin          dev  the developers' own test channel
#   output folder   default: artifacts/release (next to this folder)
#
# Result, per NINA version (3.2 and 3.3):
#   NightManager-<version>-NINA<3.x>.zip           a folder "The Night Manager" to copy into NINA's Plugins folder
#   NightManager-<version>-NINA<3.x>-manager.zip   the same files without the folder, for NINA's plugin manager
#   SHA256SUMS.txt                                 checksums of the four archives
#
# Versions: Plugin.props holds both lines: Version, the NINA 3.2 build (a.b.c.0), and Nina33Version, the NINA 3.3
# build on its own higher line. The archives and the release tag (v<a.b.c>) carry the NINA 3.2 line's a.b.c.
#
# The build is a release build (ContinuousIntegrationBuild): no folder of the building machine ends up in the
# files, and the source commit is stamped into each assembly's informational version.
# Needs: bash, the .NET SDK named in global.json, python 3 (for the archives), sha256sum.
set -euo pipefail
CHANNEL="${1:-live}"
[[ "$CHANNEL" == live || "$CHANNEL" == dev ]] || { echo "usage: build/package.sh [live|dev] [output folder]" >&2; exit 2; }
PLUGIN="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUTDIR="${2:-$PLUGIN/artifacts/release}"
mkdir -p "$OUTDIR"
OUTDIR="$(cd "$OUTDIR" && pwd)"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

PYTHON=""
for candidate in python3 python; do
    if "$candidate" -c 'import sys; sys.exit(0 if sys.version_info[0] == 3 else 1)' 2>/dev/null; then PYTHON="$candidate"; break; fi
done
[[ -n "$PYTHON" ]] || { echo "python 3 is needed to write the archives." >&2; exit 1; }

VERSION="$(sed -n 's:.*<Version Condition=[^>]*>\([0-9][0-9.]*\)</Version>.*:\1:p' "$PLUGIN/Plugin.props" | head -1)"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.0$ ]] || { echo "Plugin.props: the version must be a.b.c.0 (found '$VERSION')." >&2; exit 1; }
SHORT="${VERSION%.0}"
VERSION33="$(sed -n 's:.*<Nina33Version>\([0-9][0-9.]*\)</Nina33Version>.*:\1:p' "$PLUGIN/Plugin.props" | head -1)"
[[ "$VERSION33" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.0$ ]] || { echo "Plugin.props: Nina33Version must be a.b.c.0 (found '$VERSION33')." >&2; exit 1; }
# The NINA 3.3 line must rank above the NINA 3.2 line, or NINA 3.3 would be offered the wrong build.
[[ "$(printf '%s\n%s\n' "$VERSION" "$VERSION33" | sort -V | tail -1)" == "$VERSION33" && "$VERSION" != "$VERSION33" ]] || { echo "Plugin.props: Nina33Version ($VERSION33) must be higher than Version ($VERSION)." >&2; exit 1; }
SUFFIX=""; [[ "$CHANNEL" == dev ]] && SUFFIX="-dev"

# The commit the files are built from, and its time for the archive entries (the same source gives the same dates).
COMMIT="${NM_SOURCE_COMMIT:-$(git -C "$PLUGIN" rev-parse HEAD 2>/dev/null || true)}"
EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$PLUGIN" log -1 --format=%ct 2>/dev/null || true)}"
RELEASE=(-c Release -p:NmChannel="$CHANNEL" -p:ContinuousIntegrationBuild=true)
[[ -n "$COMMIT" ]] && RELEASE+=(-p:SourceRevisionId="$COMMIT")

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

# Runs one test project. The quiet run prints only the totals, so when a test fails its name, message and place are
# printed from the result file. A failed run's result file stays in artifacts/test-results (the CI workflow keeps
# it); a passed run's is removed, so the output folder holds only the archives.
RESULTS="$PLUGIN/artifacts/test-results"
run_tests() {   # run_tests <project folder> <NINA version> [more dotnet test arguments]
    local project="$1" version="$2"; shift 2
    local name; name="$(basename "$project")-nina$version"
    rm -f "$RESULTS/$name.trx"
    if dotnet test "$project" "${RELEASE[@]}" -p:NinaTarget="$version" --no-build -nologo -v quiet "$@" \
        --logger "trx;LogFileName=$name.trx" --results-directory "$RESULTS"; then
        rm -f "$RESULTS/$name.trx"
        return 0
    fi
    echo "==> Failed tests in $name:" >&2
    if [[ -f "$RESULTS/$name.trx" ]]; then
        tr -d '\r' < "$RESULTS/$name.trx" | awk '
            /<UnitTestResult / { failed = ($0 ~ /outcome="Failed"/); lines = 0
                if (failed && match($0, /testName="[^"]*"/)) print "  " substr($0, RSTART + 10, RLENGTH - 11) }
            failed && !/<UnitTestResult / && lines < 14 {
                text = $0; gsub(/<[^>]*>/, "", text); gsub(/&#xD;/, "", text); gsub(/&quot;/, "\"", text); gsub(/&lt;/, "<", text); gsub(/&gt;/, ">", text); gsub(/&amp;/, "\\&", text)
                if (text ~ /[^ \t]/) { print "      " text; lines++ } }
            /<\/UnitTestResult>/ { failed = 0 }' >&2 || true
    else
        echo "  (no result file was written: the test run did not start)" >&2
    fi
    return 1
}
ZIPS=()
FAILED=()
for T in 3.2 3.3; do
    case $T in 3.2) LISTED="$VERSION" ;; 3.3) LISTED="$VERSION33" ;; esac
    echo "==> NINA $T, plugin $LISTED, $CHANNEL channel, ${COMMIT:-no commit known}"
    # Always compiled afresh from the sources checked out: nothing left in bin/ or obj/ by an earlier build is reused.
    dotnet build "$PLUGIN/NightManager.slnx" "${RELEASE[@]}" -p:NinaTarget=$T --no-incremental -nologo -v quiet -clp:ErrorsOnly
    # Every test pass runs, for both NINA versions, before a failure stops the script: one run shows all of them.
    run_tests "$PLUGIN/tests/NightManager.Core.Tests" "$T" || FAILED+=("NightManager.Core.Tests, NINA $T")
    # The plugin's own tests need the Windows desktop runtime: they run where there is one (the Windows build machine).
    # Left out: the one test that starts the real service (category StartsThePlugin). It uses the machine's own
    # plugin folder and pairing, so it is run by hand on a machine set aside for it, never by a build.
    if [[ "${OS:-}" == Windows_NT ]]; then
        run_tests "$PLUGIN/tests/NightManager.Tests" "$T" --filter "TestCategory!=StartsThePlugin" || FAILED+=("NightManager.Tests, NINA $T")
    fi
    [[ ${#FAILED[@]} -eq 0 ]] || continue
    case $T in 3.2) TFM=net8.0-windows ;; 3.3) TFM=net10.0-windows ;; esac
    OUT="$PLUGIN/src/NightManager/bin/nina$T$SUFFIX/Release/$TFM"
    D="$STAGE/nina$T/The Night Manager"
    mkdir -p "$D"
    cp "$OUT/NightManager.dll" "$OUT/NightManager.Core.dll" "$OUT/LibVLCSharp.dll" "$PLUGIN/LICENSE.txt" "$PLUGIN/THIRD-PARTY-NOTICES.txt" "$D/"
    cp -r "$OUT/libvlc" "$D/"
    # The licence texts of what is shipped alongside (LibVLC and its modules, LibVLCSharp, the .NET libraries).
    mkdir -p "$D/licenses"
    cp "$PLUGIN"/licenses/*.txt "$D/licenses/"
    # The optional Startup helper.
    LAUNCHER_OUT="$PLUGIN/src/NightManager.Launcher/bin/nina$T$SUFFIX/Release/net8.0-windows"
    mkdir -p "$D/Launcher"
    cp "$LAUNCHER_OUT"/*.exe "$LAUNCHER_OUT"/*.dll "$LAUNCHER_OUT"/*.json "$D/Launcher/"
    # The pier camera helper: ZWO pier cameras run in their own process, never inside NINA.
    PIERCAM_OUT="$PLUGIN/src/NightManager.PierCam/bin/nina$T$SUFFIX/Release/net8.0-windows"
    mkdir -p "$D/PierCam"
    cp "$PIERCAM_OUT"/*.exe "$PIERCAM_OUT"/*.dll "$PIERCAM_OUT"/*.json "$D/PierCam/"

    ZIP="$OUTDIR/NightManager-$SHORT-NINA$T.zip"
    MZIP="$OUTDIR/NightManager-$SHORT-NINA$T-manager.zip"
    rm -f "$ZIP" "$MZIP"
    # Entries in a fixed order with the commit's time. The first archive keeps the "The Night Manager" folder; the
    # second has the same files with no top folder, as NINA's plugin manager unpacks into a folder of its own.
    "$PYTHON" - "$STAGE/nina$T" "$ZIP" "$MZIP" "${EPOCH:-}" <<'PY'
import os, sys, time, zipfile
stage, with_folder, flat, epoch = sys.argv[1:5]
stamp = time.gmtime(int(epoch))[:6] if epoch else None
top = "The Night Manager"

def add(archive, path, name):
    if stamp is None:
        archive.write(path, name)
        return
    if os.path.isdir(path):
        info = zipfile.ZipInfo(name.rstrip("/") + "/", stamp)
        info.external_attr = (0o40755 << 16) | 0x10
        archive.writestr(info, b"")
        return
    info = zipfile.ZipInfo(name, stamp)
    info.compress_type = zipfile.ZIP_DEFLATED
    info.external_attr = 0o100644 << 16
    with open(path, "rb") as source:
        archive.writestr(info, source.read())

def pack(target, keep_folder):
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as archive:
        base = os.path.join(stage, top)
        for root, dirs, files in os.walk(base):
            dirs.sort()
            relative = os.path.relpath(root, base).replace(os.sep, "/")
            inside = "" if relative == "." else relative + "/"
            if keep_folder:
                add(archive, root, top + "/" + inside.rstrip("/") if inside else top)
            for name in sorted(files):
                add(archive, os.path.join(root, name), (top + "/" if keep_folder else "") + inside + name)

pack(with_folder, True)
pack(flat, False)
PY
    ZIPS+=("$(basename "$ZIP")" "$(basename "$MZIP")")
    echo "    $ZIP ($(du -h "$ZIP" | cut -f1))"
    echo "    $MZIP (for NINA's plugin manager)"
done
if [[ ${#FAILED[@]} -gt 0 ]]; then
    echo "==> Tests failed, nothing was packed:" >&2
    printf '    %s\n' "${FAILED[@]}" >&2
    exit 1
fi
(cd "$OUTDIR" && sha256sum "${ZIPS[@]}" > SHA256SUMS.txt)
echo "    $OUTDIR/SHA256SUMS.txt"
