#!/bin/bash
# Turns on phone messages. Run it on the server:  sudo bash /opt/hr-platform/hr-api/deploy/aws/set-telegram.sh
# The bot token is typed here and stays on this server; it is not shown, logged or put in Git.
set -euo pipefail
cd "$(dirname "$0")"
[ -f secrets.env ] && [ -f .env ] || { echo "Deploy the system first (secrets.env and .env are missing)." >&2; exit 1; }
api="${TELEGRAM_API:-https://api.telegram.org}"

echo "1. In Telegram, open @BotFather, send /newbot and follow the steps. It gives you a token."
echo "2. Open your new bot and send it any message, for example: hello"
read -rsp "3. Paste the token here (it stays hidden) and press Enter: " token; echo
token="${token//[[:space:]]/}"
[[ "$token" =~ ^[0-9]+:[A-Za-z0-9_-]{30,}$ ]] || { echo "This does not look like a bot token." >&2; exit 1; }

# The address holds the token, so curl reads it from standard input instead of the command line.
answer=$(printf 'url = "%s/bot%s/getUpdates"\n' "$api" "$token" | curl -sS -m 15 --config -) || { echo "Telegram cannot be reached." >&2; exit 1; }
found=$(printf '%s' "$answer" | python3 -c '
import json, sys
data = json.load(sys.stdin)
if not data.get("ok"): sys.exit("Telegram refused the token.")
chats = [u["message"]["chat"] for u in data["result"] if "message" in u]
if not chats: sys.exit("The bot has no message yet. Send it a message in Telegram, then run this again.")
chat = chats[-1]
name = chat.get("title") or " ".join(filter(None, [chat.get("first_name"), chat.get("last_name")])) or "?"
print(chat["id"], "".join(c for c in name if c.isprintable()))') || exit 1
chat="${found%% *}"
read -rp "Send alerts to: ${found#* } ? [y/N] " yes
yes="${yes//[[:space:]]/}"
[[ "$yes" =~ ^[Yy]$ ]] || { echo "Nothing changed."; exit 1; }

umask 077
for file in secrets.env .env; do
    { grep -v '^TELEGRAM_' "$file" || true; echo "TELEGRAM_BOT_TOKEN=$token"; echo "TELEGRAM_CHAT_ID=$chat"; } > "$file.new"
    mv "$file.new" "$file"
done
[ -n "${SKIP_RESTART:-}" ] || docker compose up -d --no-deps gateway
echo "Phone messages are on. Open the security page and press 'Send test message'."
