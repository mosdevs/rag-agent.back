#!/usr/bin/env python3
"""Read-only TLS/auth/routing smoke checks using an approved existing test account."""
import json
import os
import ssl
import sys
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import build_opener, HTTPRedirectHandler, HTTPSHandler, Request


class NoRedirects(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def smoke(origin, token):
    parsed = urlsplit(origin)
    if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment or parsed.path not in ("", "/"):
        raise ValueError("CRA_PUBLIC_ORIGIN must be an HTTPS origin without credentials, path or query.")
    if parsed.hostname.endswith(".invalid"):
        raise ValueError("Configure a real public HTTPS origin before deployment.")
    if not token or any(character.isspace() for character in token):
        raise ValueError("An approved test-account CRA_SMOKE_ACCESS_TOKEN is required.")
    opener = build_opener(NoRedirects(), HTTPSHandler(context=ssl.create_default_context()))

    def request(path, expected, authenticated=False, method="GET", json_response=False):
        headers = {"Accept": "application/json"}
        if authenticated:
            headers["Authorization"] = "Bearer " + token
        req = Request(origin.rstrip("/") + path, headers=headers, method=method,
                      data=b"" if method == "POST" else None)
        try:
            response = opener.open(req, timeout=20)
        except HTTPError as error:
            response = error
        with response:
            if response.status != expected:
                raise ValueError(f"Smoke check failed: {method} {path.split('?')[0]} expected {expected}, received {response.status}.")
            if not json_response:
                return None
            body = response.read(1024 * 1024 + 1)
            if len(body) > 1024 * 1024:
                raise ValueError("Smoke response exceeded its bounded size.")
            return json.loads(body)

    for path in ("/api/auth/profile", "/api/chat/sessions", "/api/files"):
        request(path, 401)
    request("/api/files/internal/00000000-0000-0000-0000-000000000001/ingested", 404, method="POST")
    profile = request("/api/auth/profile", 200, authenticated=True, json_response=True)
    if not isinstance(profile, dict) or not profile.get("id"):
        raise ValueError("Auth profile did not return the approved test account.")
    for path in ("/api/chat/sessions?limit=1", "/api/files?limit=1"):
        value = request(path, 200, authenticated=True, json_response=True)
        if not isinstance(value, (dict, list)):
            raise ValueError("Protected resource did not return a JSON page.")
    negotiation = request("/hubs/chat/negotiate?negotiateVersion=1", 200, authenticated=True, method="POST", json_response=True)
    if not isinstance(negotiation, dict) or not negotiation.get("connectionToken") or not any(
            transport.get("transport") == "WebSockets" for transport in negotiation.get("availableTransports", []) if isinstance(transport, dict)):
        raise ValueError("SignalR negotiation did not offer the expected WebSocket transport.")
    print("TLS, public/private routing, JWT rejection, authenticated store reads and SignalR negotiation passed.")


if __name__ == "__main__":
    try:
        smoke(os.environ.get("CRA_PUBLIC_ORIGIN", ""), os.environ.get("CRA_SMOKE_ACCESS_TOKEN", ""))
    except (ValueError, OSError, URLError, json.JSONDecodeError):
        # Provider exceptions and response bodies can carry private account or transport details.
        print("Deployment smoke checks failed. Inspect trusted service telemetry; no response content or credentials were logged.", file=sys.stderr)
        sys.exit(1)
