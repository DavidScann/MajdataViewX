#!/usr/bin/env bash
# Validate without starting either shipped GUI application.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
UNITY_VERSION="$(awk '/^m_EditorVersion:/ {print $2}' "$ROOT/ProjectSettings/ProjectVersion.txt")"
UNITY_PATH="${UNITY_PATH:-$HOME/Unity/Hub/Editor/$UNITY_VERSION/Editor/Unity}"
EDITOR_REPO="${EDITOR_REPO:-$(dirname "$ROOT")/MajdataEdit-Neo-Linux}"
LOG_DIR="${VALIDATION_LOG_DIR:-$ROOT/dist/validation}"
SECTION="${1:-all}"
mkdir -p "$LOG_DIR"
case "$SECTION" in all|compatibility|protocol|scene|audio|media|autoplay) ;; *) echo "Unknown validation section: $SECTION" >&2; exit 2 ;; esac
run_unity() {
    local label="$1" method="$2"
    shift 2
    printf '[validate] %s\n' "$label"
    "$UNITY_PATH" -batchmode -nographics -quit -projectPath "$ROOT" \
        -executeMethod "$method" -buildTarget StandaloneLinux64 \
        -logFile "$LOG_DIR/$label.log" "$@" > "$LOG_DIR/$label.console" 2>&1
    if grep -Eq 'error CS[0-9]+|executeMethod.*could not be found|Aborting batchmode' "$LOG_DIR/$label.log"; then
        echo "Validation failed; see $LOG_DIR/$label.log" >&2
        exit 1
    fi
}
if [[ "$SECTION" == all || "$SECTION" == compatibility ]]; then
    dotnet test "$EDITOR_REPO/MajdataEdit-Neo.sln" --verbosity minimal
    dotnet run --project "$ROOT/Tests/CompatibilitySmoke/CompatibilitySmoke.csproj"
    dotnet run --project "$ROOT/Tests/CompatibilitySmoke/CompatibilitySmoke.csproj" -p:DefineConstants=UNITY_ANDROID
fi
if [[ "$SECTION" == all || "$SECTION" == protocol ]]; then
    run_unity protocol ReleaseValidation.Protocol
    grep '\[protocol-validation\] PASS:' "$LOG_DIR/protocol.log"
fi
if [[ "$SECTION" == all || "$SECTION" == scene ]]; then
    run_unity scene ReleaseValidation.Run
    grep '\[validation\] PASS:' "$LOG_DIR/scene.log"
fi
if [[ "$SECTION" == all || "$SECTION" == audio ]]; then
    run_unity audio ReleaseValidation.Audio
    grep '\[audio-validation\] PASS:' "$LOG_DIR/audio.log"
fi
if [[ "$SECTION" == all || "$SECTION" == media ]]; then
    run_unity media MediaValidation.Run
    grep '\[media-validation\] PASS:' "$LOG_DIR/media.log"
fi
if [[ "$SECTION" == all || "$SECTION" == autoplay ]]; then
    for mode in 0 1 2; do
        for fps in 30 60; do
            label="autoplay-$mode-$fps"
            run_unity "$label" DJAutoEval.Run -chartPath "$ROOT/Tests/Fixtures/compatibility-maidata.txt" \
                -fps "$fps" -mode "$mode" -strict 1
            grep '\[eval\] MISSES:' "$LOG_DIR/$label.log"
            grep -q '\[eval\] DONE' "$LOG_DIR/$label.log"
        done
    done
fi
printf '[validate] %s passed; logs: %s\n' "$SECTION" "$LOG_DIR"
