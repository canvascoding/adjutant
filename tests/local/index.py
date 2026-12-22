"""Read-only MCP tests. Populate synthetic messages with IMAP APPEND only."""
import sys
import time
import ssl
import imaplib
from email.message import EmailMessage
from urllib.request import urlopen
from check import APP, call, messages, seed


def append(c, path, address, sent=False):
    m = EmailMessage()
    m["From"], m["To"] = "alice@local.test", address
    if not sent:
        m.replace_header("From", address)
        m.replace_header("To", "alice@local.test")
    m.set_content("not for the contact index")
    assert c.append(path, None, None, m.as_bytes())[0] == "OK"


def history():
    return call("search_email_contacts", accountId="alice", query="history.local.test")


def ready():
    for _ in range(45):
        try:
            if urlopen(APP+"/health", timeout=2).status == 200:
                return
        except OSError:
            time.sleep(.5)
    raise AssertionError("service unavailable")


step = sys.argv[1]
if step == "seed":
    seed()
    with imaplib.IMAP4_SSL("imaps", ssl_context=ssl.create_default_context()) as c:
        c.login("alice", "fixture")
        c.create("History")
        for path in ["INBOX", "History", "Spam", "Trash", "Drafts", "Sent"]:
            append(c, path, path+"@history.local.test", path == "Sent")
elif step == "first":
    ready()
    result = history()
    assert result["searchComplete"] and result["returned"] == 3, result
    assert not call("search_email_contacts", accountId="bob", query="history.local.test")["contacts"]
elif step == "increment":
    with imaplib.IMAP4_SSL("imaps", ssl_context=ssl.create_default_context()) as c:
        c.login("alice", "fixture")
        append(c, "Sent", "new@history.local.test", True)
        append(c, "History", "archived@history.local.test")
        c.select("History")
        c.store("1", "+FLAGS", r"(\Deleted)")
        c.expunge()
    time.sleep(10)
    r = history()
    assert r["searchComplete"] and {x["email"].lower().split("@")[0] for x in r["contacts"]} == {"new","archived","inbox","sent"}, r
elif step == "stale":
    ready()
    result = history()
    assert result["returned"] == 4 and result["warnings"] and not result["searchComplete"], result
elif step == "recovery":
    time.sleep(12)
    result = history()
    assert result["searchComplete"] and result["returned"] == 4, result
assert len(messages()) == 0
print("PASS index", step, "Mailpit empty")
