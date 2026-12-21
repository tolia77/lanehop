#!/usr/bin/env bash
set -e

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BACKEND_DIR="$SCRIPT_DIR/recontrol_backend"
FRONTEND_DIR="$SCRIPT_DIR/recontrol_frontend"

term() {
    if [[ "$(uname)" == "Darwin" ]]; then
        # macOS: open a new iTerm2 window (Terminal.app if iTerm2 is missing).
        # The window's shell stays open after the command exits.
        local cmd="cd $(printf '%q' "$1") && $2"
        cmd="${cmd//\\/\\\\}"   # escape for an AppleScript string literal
        cmd="${cmd//\"/\\\"}"
        if open -Ra iTerm >/dev/null 2>&1; then
            osascript -e 'tell application "iTerm"' \
                      -e 'activate' \
                      -e 'set w to (create window with default profile)' \
                      -e "tell current session of w to write text \"$cmd\"" \
                      -e 'end tell' >/dev/null
        else
            osascript -e "tell application \"Terminal\" to do script \"$cmd\"" \
                      -e 'tell application "Terminal" to activate' >/dev/null
        fi
    elif command -v gnome-terminal >/dev/null 2>&1; then
        gnome-terminal --working-directory="$1" -- bash -c "$2; exec bash"
    elif command -v konsole >/dev/null 2>&1; then
        konsole --workdir "$1" -e bash -c "$2; exec bash" &
    elif command -v xterm >/dev/null 2>&1; then
        xterm -e bash -c "cd '$1' && $2; exec bash" &
    else
        echo "No supported terminal emulator found (gnome-terminal, konsole, xterm)." >&2
        exit 1
    fi
}

term "$BACKEND_DIR" "docker compose -f docker-compose.local.yml up"
term "$FRONTEND_DIR" "docker compose -f docker-compose.local.yml up"
