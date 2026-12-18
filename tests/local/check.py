"""Black-box MCP, browser-form, DAV, IMAP and SMTP checks. Only Docker-internal hosts."""
import base64
import email.policy
import html
import hashlib
import imaplib
import json
import os
import re
import ssl
import time
from email.message import EmailMessage
from http.cookiejar import CookieJar
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, build_opener, HTTPCookieProcessor, urlopen

APP = "http://app:8080"
PIT = "http://mailpit:8025/api/v1/"
DATA = bytes(range(256)) * 10
KEY = os.environ["LAB_KEY"]
browser = build_opener(HTTPCookieProcessor(CookieJar()))


def rpc(method, **params):
    req = Request(APP+"/", json.dumps(dict(id=1, jsonrpc="2.0", method=method, params=params)).encode(),
                  {"Content-Type": "application/json", "X-Api-Key": KEY,
                   "Accept": "application/json, text/event-stream"})
    raw = urlopen(req, timeout=20).read().decode()
    return json.loads(raw.split("data: ")[-1])


def call(name, error=False, **args):
    response = rpc("tools/call", name=name, arguments=args)
    if "error" in response:
        assert error, response
        return response["error"]["message"]
    result = response["result"]
    text = result["content"][0]["text"]
    assert bool(result.get("isError")) == error, (name, text[:400])
    return text if error else json.loads(text)


def token(page):
    return re.search('name="__RequestVerificationToken" value="([^"]+)"', page)[1]


def login(review):
    url = browser.open(review).url
    assert "/login" in url and "returnUrl=" in url
    csrf = token(browser.open(url).read().decode())
    data = {"_handler": "login", "Input.Token": os.environ["LAB_ADMIN"], "__RequestVerificationToken": csrf}
    assert browser.open(url, urlencode(data).encode()).url == review


def denied(req, status, client=browser):
    try:
        client.open(req)
    except HTTPError as e:
        assert e.code == status, e.code
    else:
        raise AssertionError("Unexpected access")


def request_review(args):
    result = call("send_draft", error=True, **args)
    path = re.search(r"/admin/ui/mail-review/[a-f0-9-]{36}", result)
    assert path, result
    return APP+path[0]


def decide(url, action, expected):
    page = browser.open(url).read().decode()
    assert "<script>" not in page
    assert all(value in html.unescape(page) for value in expected), page[:1400]
    denied(Request(url, b"decision=approve"), 400)
    data = urlencode(dict(decision=action, __RequestVerificationToken=token(page))).encode()
    assert browser.open(url, data).status == 200
    denied(Request(url, data), 404)


def seed():
    for name in ("alice", "bob"):
        for attempt in range(30):
            try:
                connection = imaplib.IMAP4_SSL("imaps", ssl_context=ssl.create_default_context(), timeout=5)
                break
            except OSError:
                if attempt == 29:
                    raise
                time.sleep(1)
        with connection as c:
            c.login(name, "fixture")
            c.create("Sent")
            c.create("Drafts")
            if name == "alice":
                m = EmailMessage()
                m["From"], m["To"] = "source@local.test", "alice@local.test"
                m["Subject"], m["Message-ID"] = "Original", "<case@local.test>"
                m["List-Unsubscribe"] = "<mailto:remove@local.test>"
                m.set_content("<b>Original</b>", subtype="html")
                m.add_attachment(DATA, maintype="application", subtype="octet-stream", filename="test.bin")
                assert c.append("INBOX", None, None, m.as_bytes())[0] == "OK"
                m.replace_header("From", "forged@local.test")
                assert c.append("Drafts", r"(\Draft)", None, m.as_bytes())[0] == "OK"


def messages():
    return json.load(urlopen(PIT+"messages"))["messages"]


def calendar():
    url = "https://radicale:5232/alice/lab/"
    headers = {"Authorization": "Basic "+base64.b64encode(b"alice:test").decode()}
    urlopen(Request(url, method="MKCALENDAR", headers=headers))
    event = """BEGIN:VCALENDAR
VERSION:2.0
PRODID:-//Local Lab//EN
BEGIN:VEVENT
UID:fixture@local.test
DTSTAMP:20261201T120000Z
DTSTART:20261220T100000Z
DTEND:20261220T110000Z
SUMMARY:Local DAV
END:VEVENT
END:VCALENDAR
"""
    headers["Content-Type"] = "text/calendar"
    urlopen(Request(url+"test.ics", event.replace("\n", "\r\n").encode(), headers, method="PUT"))
    calendars = call("list_calendars", accountId="calendar")
    assert calendars["calendars"], calendars
    result = call("get_calendar_events", accountId="calendar", timeZone="Europe/Berlin",
                  startDate="2026-12-20", endDate="2026-12-20")
    assert any(e["subject"] == "Local DAV" for e in result["events"]), result
    print("PASS CalDAV discovery and event read")


def main():
    seed()
    denied(Request(APP+"/", b"{}", {"Content-Type":"application/json"}), 401)
    tools = {t["name"]: t for t in rpc("tools/list")["result"]["tools"]}
    for t in tools.values():
        assert {"readOnlyHint", "destructiveHint", "openWorldHint", "idempotentHint"} <= t["annotations"].keys(), t["name"]
    assert "accountId" in tools["send_email"]["inputSchema"]["required"]
    assert "accountId" in tools["send_draft"]["inputSchema"]["required"]
    assert tools["get_emails"]["annotations"]["readOnlyHint"]
    assert tools["send_draft"]["annotations"]["destructiveHint"]
    assert not {"create_event", "respond_to_event", "delete_event", "update_event"} & tools.keys()
    accounts = call("list_accounts")["accounts"]
    assert {a["senderAddress"] for a in accounts if a["provider"] == "imap"} == {
        "alice@local.test", "bob@local.test"}
    assert not next(a for a in accounts if a["accountId"] == "calendar")["permissions"]["calendarWrite"]
    print("PASS MCP auth, sender selection and annotations", len(tools))
    alice = dict(accountId="alice")
    src = dict(**alice, emailId=call("get_emails", **alice)["emails"][0]["id"])
    assert not call("get_emails", accountId="bob")["emails"]
    detail = call("get_email_details", **src)
    assert "<b>Original</b>" in detail["body"]
    file = call("get_email_attachment", **src, attachmentId=detail["attachments"][0]["attachmentId"], mode="inline")
    assert base64.b64decode(file["base64Content"]) == DATA
    fake = call("get_emails", **alice, folder="Drafts")["emails"][0]
    assert "sender" in call("send_draft", error=True, **alice, draftId=fake["id"]).lower()
    call("unsubscribe_from_email", error=True, **src, method="mailto")
    call("send_email", error=True, to=["x@local.test"], subject="no")
    call("send_email", error=True, **alice, to=["x@local.test"], subject="no")
    call("send_draft", error=True, draftId=fake["id"])
    print("PASS IMAP isolation, original bytes, forged sender and bypass rejection")
    d = call("create_draft", **alice, to=["dest@local.test"], subject="draft",
             cc=["cc@local.test"], bcc=["hidden@local.test"], body="<script>test</script>",
             attachments=[dict(name="test.bin", base64Content=file["base64Content"])])
    args = dict(**alice, draftId=d["draftId"])
    url = request_review(args)
    login(url)
    assert "/login" in urlopen(Request(url, headers={"X-Api-Key":KEY})).url
    decide(url, "deny", ["hidden@local.test"])
    url = request_review(args)
    changed = call("update_draft", **args, subject="intermediate")
    denied(Request(url), 404)
    args["draftId"] = changed["draftId"]
    url = request_review(args)
    decide(url, "approve", ["intermediate"])
    d = call("update_draft", **args, subject="edited")
    call("send_draft", error=True, **args)
    args["draftId"] = d["draftId"]
    url = request_review(args)
    assert url == request_review(args)
    assert not messages()
    decide(url, "approve", ["alice@local.test", "dest@local.test", "cc@local.test",
                            "hidden@local.test", "edited", "<script>test</script>", "test.bin"])
    assert call("send_draft", **args)["success"]
    call("send_draft", error=True, **args)
    print("PASS login, CSRF, decline, edit invalidation, review, single-use send")
    for kind, extra in [("reply", {}), ("forward", dict(to=["forward@local.test"]))]:
        d = call("create_response_draft", **src, kind=kind, body="<p>Response</p>", **extra)
        args = dict(**alice, draftId=d["draftId"])
        decide(request_review(args), "approve", ["Response"])
        assert call("send_draft", **args)["success"]
    stash = call("get_email_attachment", **src, attachmentId=detail["attachments"][0]["attachmentId"])
    d = call("create_draft", accountId="bob", to=["dest@local.test"], subject="second",
             body="<b>Bob</b>", attachments=[dict(attachmentId=stash["attachmentId"])])
    args = dict(accountId="bob", draftId=d["draftId"])
    decide(request_review(args), "approve", ["bob@local.test", hashlib.sha256(DATA).hexdigest().upper()])
    assert call("send_draft", **args)["success"]
    received = messages()
    assert len(received) == 4, len(received)
    for item in received:
        raw = urlopen(PIT+"message/"+item["ID"]+"/raw").read()
        m = email.message_from_bytes(raw, policy=email.policy.default)
        assert m["From"] == ("bob@local.test" if m["Subject"] == "second" else "alice@local.test")
        assert m.get_body().get_content_type() == "text/html"
        # Mailpit prepends envelope Bcc before its Return-Path and Received trace.
        # The submitted message headers below the trace must not contain Bcc.
        assert b"\r\nBcc:" not in raw.split(b"Received:", 1)[1].split(b"\r\n\r\n", 1)[0]
        if m["Subject"] == "edited":
            assert [b["Address"] for b in item["Bcc"]] == ["hidden@local.test"]
            assert m["Cc"] == "cc@local.test" and m["To"] == "dest@local.test"
        else:
            assert not m["Bcc"]
        if m["Subject"] in ("edited", "Fw: Original", "second"):
            assert [a.get_payload(decode=True) for a in m.iter_attachments()] == [DATA]
        if m["Subject"] == "Re: Original":
            assert m["In-Reply-To"] == "<case@local.test>"
    assert {m["Subject"] for m in received} == {"edited", "Re: Original", "Fw: Original", "second"}
    print("PASS Mailpit STARTTLS, HTML, reply threading, forward, attachment equality and two senders")
    calendar()


main()
