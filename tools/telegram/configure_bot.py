"""Configure Telegram Bot API credentials with Windows user DPAPI, no plaintext credential file."""
import json
import getpass
import os
import secrets
from pathlib import Path
from windows_dpapi import protect
state = Path(os.environ["LOCALAPPDATA"]) / "OpenFill"
state.mkdir(parents=True, exist_ok=True)
while True:
    token = getpass.getpass("Telegram bot token: ").strip()
    if token and ":" in token:
        break
    print("No valid token received. Paste the complete token and press Enter.")
code = secrets.token_urlsafe(16)
path = state / "telegram_bridge_credentials.dpapi.json"
path.write_text(json.dumps({"token": protect(token), "pairing": protect(code)}), encoding="utf-8")
print("Credential file:", path)
print("Pairing command for the user's private Telegram chat: /pair", code)
