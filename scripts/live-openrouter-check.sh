#!/usr/bin/env bash
#
# Live OpenRouter check for Meminerva.
#
# Your API key never passes through the agent: this script reads it locally with a hidden
# prompt (no shell history, no command line, no conversation) and sends it only to
# openrouter.ai. Nothing prints the key.
#
#   bash scripts/live-openrouter-check.sh          # cheap: 1 chat + 1 embeddings call
#   bash scripts/live-openrouter-check.sh --full   # ALSO run the CLI end-to-end (costs real money)
#
# Set these to override:
#   MEMINERVA_BASE_URL, MEMINERVA_CHAT_MODEL, MEMINERVA_EMBED_MODEL, MEMINERVA_HTTP_REFERER, MEMINERVA_APP_TITLE

set -euo pipefail

BASE_URL="${MEMINERVA_BASE_URL:-https://openrouter.ai/api/v1}"
CHAT_MODEL="${MEMINERVA_CHAT_MODEL:-openai/gpt-4o-mini}"
EMBED_MODEL="${MEMINERVA_EMBED_MODEL:-openai/text-embedding-3-small}"

if [ -z "${MEMINERVA_API_KEY:-}" ]; then
    read -rsp "OpenRouter API key (input hidden): " MEMINERVA_API_KEY
    echo
fi
if [ -z "${MEMINERVA_API_KEY:-}" ]; then
    echo "no key provided" >&2
    exit 2
fi

# NOTE: the temp dir must be a Windows-visible path — native curl.exe cannot write to MSYS
# '/tmp/...'. A relative dir inside the repo works and is cleaned up on exit.
TMP="$(mktemp -d ./.livecheck.XXXXXX)"
trap 'rm -rf "$TMP"' EXIT

# status_of <path> <out-file> [json-body] -> prints HTTP status (or 000 on transport failure)
status_of() {
    local path="$1" out="$2" body="${3:-}" code
    if [ -n "$body" ]; then
        code=$(curl -sS -o "$out" -w '%{http_code}' "$BASE_URL/$path" \
            -H "Authorization: Bearer $MEMINERVA_API_KEY" \
            -H 'Content-Type: application/json' \
            -H "HTTP-Referer: ${MEMINERVA_HTTP_REFERER:-https://localhost/meminerva}" \
            -H "X-OpenRouter-Title: ${MEMINERVA_APP_TITLE:-Meminerva}" \
            --data "$body" 2>/dev/null || true)
    else
        code=$(curl -sS -o "$out" -w '%{http_code}' "$BASE_URL/$path" \
            -H "Authorization: Bearer $MEMINERVA_API_KEY" 2>/dev/null || true)
    fi
    # curl prints the status last; if it died before that, stdout is empty.
    [ -n "$code" ] || code="000"
    printf '%s' "$code"
}

fail=0

echo "== 1/3 reachability =="
echo "   base: $BASE_URL"
models_code=$(status_of "models" "$TMP/models.json")
echo "   GET /models -> HTTP $models_code"
if [ "$models_code" != "200" ]; then
    echo "   !! cannot reach the API (check the base URL / network)"
    fail=1
fi

echo
echo "== 2/3 chat: $CHAT_MODEL =="
chat_code=$(status_of "chat/completions" "$TMP/chat.json" \
    "{\"model\":\"$CHAT_MODEL\",\"messages\":[{\"role\":\"user\",\"content\":\"Reply with the single word: ok\"}],\"max_tokens\":5}")
echo "   POST /chat/completions -> HTTP $chat_code"
if [ "$chat_code" = "200" ]; then
    # Same shape OpenAiCompatibleChatClient parses: choices[0].message.content
    if grep -q '"choices"' "$TMP/chat.json"; then
        echo "   choices[0].message.content present: yes"
        sed -n 's/.*"content":[[:space:]]*"\([^"]*\)".*/   reply: \1/p' "$TMP/chat.json" | head -1
    else
        echo "   !! response has no 'choices' — our parser would return empty text"
        head -c 300 "$TMP/chat.json"; echo
        fail=1
    fi
else
    head -c 400 "$TMP/chat.json" 2>/dev/null; echo
    fail=1
fi

echo
echo "== 3/3 embeddings: $EMBED_MODEL =="
embed_code=$(status_of "embeddings" "$TMP/embed.json" \
    "{\"model\":\"$EMBED_MODEL\",\"input\":[\"hello from meminerva\"],\"encoding_format\":\"float\"}")
echo "   POST /embeddings -> HTTP $embed_code"
if [ "$embed_code" = "200" ]; then
    if grep -q '"embedding"' "$TMP/embed.json"; then
        dims=$(sed -n 's/.*"embedding":[[:space:]]*\[\([^]]*\)\].*/\1/p' "$TMP/embed.json" | tr ',' '\n' | grep -c '[0-9]' || true)
        echo "   data[0].embedding present: yes (${dims} dimensions returned)"
    else
        echo "   !! response has no 'embedding' — vector parsing would break"
        head -c 300 "$TMP/embed.json"; echo
        fail=1
    fi
else
    head -c 400 "$TMP/embed.json" 2>/dev/null; echo
    fail=1
fi

if [ "$fail" -ne 0 ]; then
    echo
    echo "RESULT: one or more live checks FAILED (see above)."
    exit 1
fi

echo
echo "RESULT: OpenRouter reachable; chat + embeddings match the shapes Meminerva parses."

if [ "${1:-}" = "--full" ]; then
    echo
    echo "== 4/4 end-to-end CLI (this makes many model calls and COSTS MONEY) =="
    echo "   indexing one small project, then summarizing it with the real model..."
    export MEMINERVA_BASE_URL="$BASE_URL"
    export MEMINERVA_CHAT_MODEL="$CHAT_MODEL"
    export MEMINERVA_EMBED_MODEL="$EMBED_MODEL"
    dotnet run --project src/Meminerva.Cli -- index src/Meminerva.Storage --out .meminerva-live
    dotnet run --project src/Meminerva.Cli -- summarize --llm --force --out .meminerva-live
    echo
    echo "   inspect the real (LLM-written) summaries:"
    dotnet run --project src/Meminerva.Cli -- query "how does the vector store search work" --out .meminerva-live
fi
