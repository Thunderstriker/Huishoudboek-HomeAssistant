#!/usr/bin/env python3
"""Obtain a Gmail refresh token locally for a dedicated Huishoudboek invoice mailbox."""

import argparse
import base64
import hashlib
import json
import secrets
import sys
import tempfile
import time
import webbrowser
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from urllib.error import URLError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import Request, urlopen


SCOPE = "https://www.googleapis.com/auth/gmail.modify"


def authorize(client, mailbox):
    state = secrets.token_urlsafe(32)
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    callback = {}

    class Callback(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass  # The callback URL contains a one-time authorization code.

        def do_GET(self):
            url = urlsplit(self.path)
            values = parse_qs(url.query)
            valid = url.path == "/" and self.headers.get("Host") == expected_host and values.get("state") == [state]
            if not valid:
                self.send_error(404)
                return
            callback.update(values)
            self.send_response(200)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Referrer-Policy", "no-referrer")
            self.end_headers()
            self.wfile.write(b"Google returned control to Huishoudboek. Close this tab and check the terminal.")

    with HTTPServer(("127.0.0.1", 0), Callback) as server:
        expected_host = f"127.0.0.1:{server.server_port}"
        redirect = f"http://{expected_host}/"
        params = urlencode({
            "client_id": client["client_id"], "redirect_uri": redirect, "response_type": "code",
            "scope": SCOPE, "access_type": "offline", "prompt": "consent select_account",
            "login_hint": mailbox, "state": state, "code_challenge": challenge, "code_challenge_method": "S256",
        })
        url = "https://accounts.google.com/o/oauth2/v2/auth?" + params
        print("Choose the dedicated invoice account in your browser. If no tab opens, paste this URL into it:")
        print(url)
        webbrowser.open(url)
        server.timeout = 1
        deadline = time.monotonic() + 300
        while not callback and time.monotonic() < deadline:
            server.handle_request()

    if not callback.get("code"):
        raise ValueError("Google did not return authorization. Check the consent screen and try again.")
    fields = urlencode({
        "client_id": client["client_id"], "client_secret": client["client_secret"], "code": callback["code"][0],
        "redirect_uri": redirect, "grant_type": "authorization_code", "code_verifier": verifier,
    }).encode()
    with urlopen(Request("https://oauth2.googleapis.com/token", data=fields), timeout=20) as response:
        token = json.load(response)
    if not token.get("refresh_token") or token.get("scope") != SCOPE:
        raise ValueError("Google did not issue a refresh token with the requested Gmail scope.")
    profile_request = Request("https://gmail.googleapis.com/gmail/v1/users/me/profile", headers={"Authorization": "Bearer " + token["access_token"]})
    with urlopen(profile_request, timeout=20) as response:
        address = json.load(response)["emailAddress"].lower()
    if address != mailbox:
        raise ValueError("Google authorized a different account. Run the script again with the dedicated account.")
    return {"clientId": client["client_id"], "clientSecret": client["client_secret"], "refreshToken": token["refresh_token"]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("client_json", type=Path, help="Downloaded Google OAuth Desktop app client JSON")
    parser.add_argument("mailbox", help="Dedicated invoice address ending in @gmail.com")
    args = parser.parse_args()
    mailbox = args.mailbox.strip().lower()
    if not mailbox.endswith("@gmail.com") or mailbox.count("@") != 1:
        parser.error("Enter the dedicated @gmail.com mailbox address.")
    try:
        client = json.loads(args.client_json.read_text(encoding="utf-8-sig"))["installed"]
        result = authorize(client, mailbox)
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", prefix="huishoudboek-gmail-", suffix=".json", delete=False) as output:
            json.dump(result, output)
            filename = output.name
    except (OSError, KeyError, ValueError, URLError) as error:
        if type(error) is ValueError:
            print(str(error), file=sys.stderr)
        else:
            print("Authorization failed. Check the Desktop app client file, Gmail API, account access and network connection.", file=sys.stderr)
        return 1
    print("Upload this private file in Huishoudboek → Instellingen → Facturen → Facturen per e-mail:")
    print(filename)
    return 0


if __name__ == "__main__":
    sys.exit(main())
