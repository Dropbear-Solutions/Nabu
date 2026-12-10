"""DEP-12 (ADR 0054): drives a Nabu that has no route to the internet, from inside its own network.

Run by eng/airgap/run.sh in a container on the same internal Docker network as Nabu's web server and Mailpit. It talks
to the web server directly, sending the headers the TLS proxy in front of it would send, and goes through what people
do on day one: create the first account, make an API token, record a guide whose screenshot shows an email address
(found only by reading the screenshot, so OCR must work offline), export it to PDF (Chromium inside the image) and
invite someone (the email reaches the local mail server). Only the Python standard library is used.
"""

import http.client
import json
import os
import re
import sys
import time
import urllib.parse
import uuid

WEB_HOST = os.environ.get("NABU_WEB_HOST", "web")
WEB_PORT = int(os.environ.get("NABU_WEB_PORT", "8080"))
MAILPIT_HOST = os.environ.get("MAILPIT_HOST", "mailpit")
SETUP_CODE = os.environ["NABU_SETUP_CODE"]
SCREENSHOT = os.environ.get("NABU_SCREENSHOT", "/airgap/screenshot.png")
PASSWORD = "Correct-Horse-42"
TOKEN_PATTERN = re.compile(r'name="__RequestVerificationToken" type="hidden" value="([^"]+)"')


def step(message):
    print(f"==> {message}", flush=True)


def fail(message):
    print(f"FAILED: {message}", file=sys.stderr, flush=True)
    sys.exit(1)


class Browser:
    """Requests as a browser behind the TLS proxy makes them: cookies kept by hand (they are Secure), no redirects followed."""

    def __init__(self):
        self.cookies = {}
        self.bearer = None

    def request(self, method, path, body=None, content_type=None, accept=None):
        headers = {"X-Forwarded-Proto": "https", "X-Forwarded-For": "192.0.2.10"}
        if self.cookies:
            headers["Cookie"] = "; ".join(f"{k}={v}" for k, v in self.cookies.items())
        if self.bearer:
            headers["Authorization"] = f"Bearer {self.bearer}"
        if content_type:
            headers["Content-Type"] = content_type
        if accept:
            headers["Accept"] = accept
        connection = http.client.HTTPConnection(WEB_HOST, WEB_PORT, timeout=120)
        try:
            connection.request(method, path, body=body, headers=headers)
            response = connection.getresponse()
            data = response.read()
            for header, value in response.getheaders():
                if header.lower() == "set-cookie":
                    name, _, rest = value.partition("=")
                    cookie_value = rest.split(";", 1)[0]
                    if cookie_value:
                        self.cookies[name.strip()] = cookie_value
                    else:
                        self.cookies.pop(name.strip(), None)
            return response.status, dict((k.lower(), v) for k, v in response.getheaders()), data
        finally:
            connection.close()

    def page(self, path):
        status, headers, data = self.request("GET", path)
        if status != 200:
            fail(f"GET {path} answered {status}")
        html = data.decode("utf-8")
        match = TOKEN_PATTERN.search(html)
        if not match:
            fail(f"{path} has no antiforgery token")
        return html, match.group(1)

    def submit(self, path, token, fields):
        body = urllib.parse.urlencode([("__RequestVerificationToken", token)] + fields)
        return self.request("POST", path, body.encode("utf-8"), "application/x-www-form-urlencoded")

    def json(self, method, path, payload=None, expected=(200,)):
        body = None if payload is None else json.dumps(payload).encode("utf-8")
        status, headers, data = self.request(method, path, body, "application/json" if body else None, "application/json")
        if status not in expected:
            fail(f"{method} {path} answered {status}: {data[:500]!r}")
        return json.loads(data) if data else None, headers


def wait_until_ready():
    step("Waiting for Nabu to be ready")
    deadline = time.time() + 300
    while time.time() < deadline:
        try:
            status, _, _ = Browser().request("GET", "/health/ready")
            if status == 200:
                return
        except OSError:
            pass
        time.sleep(3)
    fail("Nabu was not ready within 5 minutes")


def multipart(parts):
    boundary = uuid.uuid4().hex
    body = bytearray()
    for name, filename, content_type, data in parts:
        body += f"--{boundary}\r\n".encode()
        body += f'Content-Disposition: form-data; name="{name}"; filename="{filename}"\r\n'.encode()
        body += f"Content-Type: {content_type}\r\n\r\n".encode()
        body += data + b"\r\n"
    body += f"--{boundary}--\r\n".encode()
    return bytes(body), f"multipart/form-data; boundary={boundary}"


def main():
    wait_until_ready()
    owner = Browser()

    step("Creating the first account with the setup code")
    _, token = owner.page("/Setup")
    status, headers, data = owner.submit("/Setup", token, [
        ("Input.SetupCode", SETUP_CODE),
        ("Input.WorkspaceName", "Acme"),
        ("Input.DisplayName", "Olive Owner"),
        ("Input.Email", "owner@example.com"),
        ("Input.Password", PASSWORD),
        ("Input.ConfirmPassword", PASSWORD),
    ])
    if status != 302:
        fail(f"setup answered {status}: {data[:500]!r}")

    step("Making an API token")
    _, token = owner.page("/Account/Tokens")
    fields = [("Input.Name", "Air-gapped test"), ("Input.Days", "90"), ("Input.WorkspaceId", "")]
    fields += [("Input.Scopes", scope) for scope in ("guides:read", "guides:write", "recordings:write", "sharing")]
    status, headers, data = owner.submit("/Account/Tokens?handler=Create", token, fields)
    html = data.decode("utf-8")
    if status == 302:
        html, _ = owner.page(headers["location"])
    secret = re.search(r'id="new-secret-value" value="([^"]+)"', html)
    if not secret:
        fail("the new token was not shown")
    api = Browser()
    api.bearer = secret.group(1)

    step("Recording a guide whose screenshot shows an email address")
    recording, _ = api.json("POST", "/api/v1/recordings", expected=(201,))
    with open(SCREENSHOT, "rb") as file:
        screenshot = file.read()
    viewport = {"width": 1280, "height": 720}
    events = [
        {"version": 1, "sequence": 1, "type": "navigate", "timestamp": "2026-12-07T09:00:01Z", "url": "https://expenses.example.com/",
         "title": "Expenses", "viewport": viewport, "devicePixelRatio": 1},
        {"version": 1, "sequence": 2, "type": "click", "timestamp": "2026-12-07T09:00:02Z", "url": "https://expenses.example.com/",
         "title": "Expenses", "viewport": viewport, "devicePixelRatio": 1,
         "target": {"tag": "button", "label": "New expense", "selector": "#new", "boundingBox": {"x": 60, "y": 320, "width": 300, "height": 60}}},
    ]
    for event in events:
        body, content_type = multipart([
            ("event", "event.json", "application/json", json.dumps(event).encode("utf-8")),
            ("image", "screenshot.png", "image/png", screenshot),
        ])
        status, _, data = api.request("POST", f"/api/v1/recordings/{recording['id']}/steps", body, content_type)
        if status != 204:
            fail(f"uploading step {event['sequence']} answered {status}: {data[:500]!r}")
    api.json("POST", f"/api/v1/recordings/{recording['id']}/complete", {"eventCount": len(events)}, expected=(202,))

    deadline = time.time() + 300
    while True:
        recording, _ = api.json("GET", f"/api/v1/recordings/{recording['id']}")
        if recording.get("guideId"):
            break
        if str(recording.get("status")).lower() == "failed":
            fail(f"generation failed: {recording.get('failureReason')}")
        if time.time() > deadline:
            fail("the guide was not generated within 5 minutes")
        time.sleep(2)
    guide_id = recording["guideId"]

    step("Checking that the email address in the screenshot was found (OCR on this server)")
    deadline = time.time() + 180
    while True:
        guide, _ = api.json("GET", f"/api/v1/guides/{guide_id}")
        found = [r for s in guide.get("steps", []) for r in ((s.get("view") or {}).get("redactions") or []) if str(r.get("kind")).lower() == "email"]
        if found:
            break
        if time.time() > deadline:
            fail(f"no email address was found in the screenshots: {json.dumps(guide)[:1500]}")
        time.sleep(3)

    step("Exporting the guide to PDF (Chromium inside the image)")
    export, headers = api.json("POST", f"/api/v1/guides/{guide_id}/exports", {"format": "pdf"}, expected=(202,))
    location = headers["location"]
    deadline = time.time() + 300
    while export.get("status") not in ("Succeeded", "Failed"):
        if time.time() > deadline:
            fail("the PDF was not made within 5 minutes")
        time.sleep(2)
        export, _ = api.json("GET", location)
    if export["status"] != "Succeeded":
        fail(f"the PDF export failed: {export.get('failureReason')}")
    status, _, pdf = api.request("GET", export["downloadUrl"])
    if status != 200 or not pdf.startswith(b"%PDF"):
        fail(f"the PDF download answered {status}")

    step("Checking that pages offer uploaded videos only (PAG-02)")
    page, _ = api.json("POST", "/api/v1/pages", {"title": "Air-gapped page"}, expected=(201,))
    api.json("POST", f"/api/v1/pages/{page['id']}/blocks", {"kind": "Video", "videoUrl": "https://www.youtube.com/watch?v=aqz-KE-bpKQ"}, expected=(400,))

    step("Inviting someone (the email reaches the server's own mail server)")
    _, token = owner.page("/w/acme/members")
    status, _, data = owner.submit("/w/acme/members?handler=Invite", token, [("Invite.Email", "new.person@example.com"), ("Invite.Role", "Viewer")])
    if status not in (200, 302):
        fail(f"the invitation answered {status}")
    deadline = time.time() + 120
    while True:
        connection = http.client.HTTPConnection(MAILPIT_HOST, 8025, timeout=30)
        connection.request("GET", "/api/v1/messages")
        messages = json.loads(connection.getresponse().read())
        connection.close()
        if any(to.get("Address") == "new.person@example.com" for m in messages.get("messages", []) for to in m.get("To", [])):
            break
        if time.time() > deadline:
            fail("the invitation email did not arrive")
        time.sleep(2)

    step("Everything worked without the internet")


if __name__ == "__main__":
    main()
