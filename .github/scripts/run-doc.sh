#!/usr/bin/env bash
# Runs the commands of a Markdown page in the current folder, the way a reader does.
#   ```bash             each line runs in order.
#   ```bash background  the same, but each line keeps running until the end of the page.
#   ```csharp           becomes Program.cs.
#   ```text             must equal the output of the command before it.
# Other blocks are ignored. Every wrong answer is printed, and then the script fails.
# Usage: run-doc.sh <page.md>
set -euo pipefail
set -m # Each background job gets its own process group, so stop() also ends what `dotnet run` started.

page=$1 logs=$(mktemp -d) kind="" block="" output="" answers=0 wrong=0 pids=()

stop() {
    local code=$?
    for pid in ${pids[@]+"${pids[@]}"}; do kill -- "-$pid" 2>/dev/null || true; done
    if [ "$code" = 0 ]; then
        echo "PASS: $page, $answers answers"
    else
        echo "FAIL: $page. The output of its programs:" >&2
        cat "$logs"/* >&2 2>/dev/null || true
    fi
    rm -rf "$logs"
}
trap stop EXIT

# A reader types slowly. This script waits instead: for a server that starts (curl fails) and for a service that
# starts (Restate answers META0003).
curl() {
    local answer
    for _ in {1..60}; do
        if answer=$(command curl -sS "$@" 2>&1) && [[ $answer != *META0003* ]]; then
            printf '%s\n' "$answer"
            return
        fi
        sleep 1
    done
    printf '%s\n' "$answer" >&2
    return 1
}

run_line() {
    [ -n "$1" ] || return 0
    echo "\$ $1"
    if [ "$kind" = "bash background" ]; then
        eval "$1" > "$logs/${#pids[@]}" 2>&1 &
        pids+=($!)
    else
        eval "$1" > "$logs/output"
        output=$(cat "$logs/output")
        echo "$output"
    fi
}

end_block() {
    case $kind in
        "bash" | "bash background")
            while IFS= read -r command <&3; do run_line "$command"; done 3<<< "${block%$'\n'}" ;;
        csharp) printf '%s' "$block" > Program.cs ;;
        text)
            answers=$((answers + 1))
            if [ "$output" != "${block%$'\n'}" ]; then
                echo "WRONG: the page says '${block%$'\n'}', the command printed '$output'" >&2
                wrong=$((wrong + 1))
            fi ;;
    esac
}

while IFS= read -r line <&4; do
    if [[ $line =~ ^(\ *)\`\`\`(.*)$ ]]; then
        if [ -n "$kind" ]; then
            end_block
            kind=""
        else
            indent=${#BASH_REMATCH[1]} kind=${BASH_REMATCH[2]:-none} block=""
        fi
    elif [ -n "$kind" ]; then
        block+="${line:$indent}"$'\n'
    fi
done 4< "$page"

[ "$answers" -gt 0 ] || { echo "No \`\`\`text block: nothing was checked." >&2; exit 1; }
[ "$wrong" = 0 ] || { echo "$wrong of $answers answers are wrong." >&2; exit 1; }
