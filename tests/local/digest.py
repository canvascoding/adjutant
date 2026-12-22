"""ALL-INKL-style DAV fixture. Docker-internal, synthetic credentials only."""
import hashlib
import os
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ssl
from urllib.request import parse_http_list, parse_keqv_list

ROOT = "/calendars/fixture/1/"
EVENT = """BEGIN:VCALENDAR
VERSION:2.0
PRODID:-//Lab//EN
BEGIN:VEVENT
UID:digest@local.test
DTSTAMP:20261201T120000Z
DTSTART:20261220T100000Z
DTEND:20261220T110000Z
SUMMARY:Digest fixture
END:VEVENT
END:VCALENDAR
""".replace("\n", "\r\n")


def md5(text):
    return hashlib.md5(text.encode(), usedforsecurity=False).hexdigest()


resources = {ROOT + "event.ics": EVENT.encode()}


first = datetime.now(timezone.utc).date() - timedelta(days=6)
resources[ROOT + "series.ics"] = (EVENT.replace("digest@local.test", "series@local.test")
    .replace("20261220T100000Z", first.strftime("%Y%m%dT120000Z"))
    .replace("20261220T110000Z", first.strftime("%Y%m%dT130000Z"))
    .replace("SUMMARY:Digest fixture", "SUMMARY:Weekly lab\r\nRRULE:FREQ=WEEKLY\r\nATTENDEE:mailto:fixture@local.test")).encode()

BOOK = "/addressbooks/cardfixture/1/"
CARDS = {
    "one.vcf": "FN:María Muster\nORG:Colegio Prueba\nTITLE:Dirección\nEMAIL;TYPE=WORK:one@local.test\nEMAIL:alt@local.test",
    "two.vcf": "FN:Max Müller\nORG:Schule Beispiel\nTEL;TYPE=WORK:+123456\nEMAIL:two@local.test"
}
CARDS = {name: ("BEGIN:VCARD\nVERSION:3.0\n"+fields+"\nEND:VCARD\n").replace("\n", "\r\n")
         for name, fields in CARDS.items()}


if os.getenv("PAGE_FIXTURE"):
    for n in range(10000):
        name = "Álvarez" if n < 75 else "Smith"
        CARDS[f"test{n}.vcf"] = f"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:{name} {n}\r\nORG:Escuela\r\nEMAIL:test{n}@lab.example\r\nEND:VCARD\r\n"

class Dav(BaseHTTPRequestHandler):
    def contacts(self, body):
        assert self.headers["Host"] == "carddav.all-inkl.com"
        name = self.path.removeprefix(BOOK)
        if self.command == "PUT":
            assert name.endswith(".vcf") and "/" not in name and name not in ("one.vcf", "two.vcf")
            exists = name in CARDS
            valid = (self.headers.get("If-Match") == '"'+md5(CARDS[name])+'"' if exists
                     else self.headers.get("If-None-Match") == "*")
            if valid:
                CARDS[name] = body.decode()
            self.send_response((204 if exists else 201) if valid else 412)
            self.end_headers()
            return
        if self.command in ("GET", "DELETE") and name not in CARDS:
            self.send_error(404)
            return
        if self.command == "DELETE":
            assert name not in ("one.vcf", "two.vcf")
            valid = self.headers.get("If-Match") == '"'+md5(CARDS[name])+'"'
            if valid:
                del CARDS[name]
            self.send_response(204 if valid else 412)
            self.end_headers()
            return
        if self.command == "GET":
            self.send_response(200)
            self.send_header("ETag", '"'+md5(CARDS[name])+'"')
            self.send_header("Content-Type", "text/vcard")
            self.end_headers()
            self.wfile.write(CARDS[name].encode())
            return
        assert self.path == BOOK
        if self.command == "PROPFIND":
            assert self.headers["Depth"] == "0"
            props = {BOOK: "<d:resourcetype><d:collection/><c:addressbook/></d:resourcetype><d:displayname>Testbuch</d:displayname><d:current-user-privilege-set><d:privilege><d:write/></d:privilege></d:current-user-privilege-set>"}
        else:
            assert self.command == "REPORT" and b"addressbook-query" in body
            props = {BOOK+n: f"<c:address-data>{v}</c:address-data>" for n, v in CARDS.items()}
            props["/addressbooks/other/1/out.vcf"] = props[BOOK+"two.vcf"]
        self.send_response(207)
        self.send_header("Content-Type", "application/xml")
        self.end_headers()
        rows = "".join(f"<d:response><d:href>{href}</d:href><d:propstat><d:prop>{prop}</d:prop>"
                       "<d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>" for href, prop in props.items())
        self.wfile.write(('<d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:carddav">'
                          + rows + '</d:multistatus>').encode())


    def read_calendar(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        auth = self.headers.get("Authorization", "")
        if not auth:
            self.send_response(401)
            self.send_header("WWW-Authenticate", 'Digest realm="Lab",qop="auth",nonce="lab-nonce",opaque="lab"')
            self.end_headers()
            return
        assert auth.startswith("Digest ")
        props = parse_keqv_list(parse_http_list(auth[7:]))
        assert props["uri"] == self.path and props["username"] == "fixture"
        ha1 = md5("fixture:Lab:synthetic-local-only")
        ha2 = md5(f"{self.command}:{self.path}")
        assert props["response"] == md5(f"{ha1}:lab-nonce:{props['nc']}:{props['cnonce']}:auth:{ha2}")
        if self.path.startswith(BOOK):
            return self.contacts(body)
        if self.command == "OPTIONS":
            assert self.path == ROOT
            self.send_response(200)
            self.send_header("DAV", "1, 3, calendar-access")
            self.end_headers()
            return
        href = ROOT
        if self.command == "PROPFIND":
            assert self.path == ROOT and self.headers["Depth"] == "0" and b"resourcetype" in body
            prop = "<d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Digest</d:displayname>"
        elif self.command == "REPORT":
            assert self.path == ROOT and b"calendar-query" in body
            if os.getenv("PAGE_FIXTURE"):
                self.send_response(207)
                self.send_header("Content-Type","application/xml")
                self.end_headers()
                self.wfile.write(b'<d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">')
                for i in range(5000):
                    event = EVENT.replace("digest@",f"digest{i}@")
                    self.wfile.write(f'<d:response><d:href>{ROOT}{i}.ics</d:href><d:propstat><d:prop><c:calendar-data>{event}</c:calendar-data></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>'.encode())
                self.wfile.write(b'</d:multistatus>')
                return
            href += "event.ics"
            prop = f"<c:calendar-data>{EVENT}</c:calendar-data>"
        else:
            assert self.path.startswith(ROOT) and self.path.endswith(".ics")
            data = resources.get(self.path)
            etag = '"' + md5(data.decode()) + '"' if data else None
            if self.command == "PUT":
                assert self.path != ROOT + "event.ics"
                if self.path == ROOT + "series.ics":
                    assert self.headers.get("Schedule-Reply") == "F"
                    assert body.replace(b";UNTIL=" + (first + timedelta(days=7)).strftime("%Y%m%dT115959Z").encode(), b"") == data
                valid = self.headers.get("If-Match") == etag if data else self.headers.get("If-None-Match") == "*"
                if valid:
                    resources[self.path] = body
                self.send_response((204 if data else 201) if valid else 412)
                self.end_headers()
                return
            if not data:
                self.send_error(404)
                return
            self.send_response(200)
            self.send_header("ETag", etag)
            self.send_header("Content-Type", "text/calendar")
            self.end_headers()
            self.wfile.write(data)
            return
        self.send_response(207)
        self.send_header("Content-Type", "application/xml")
        self.end_headers()
        self.wfile.write(f"""<d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
          <d:response><d:href>{href}</d:href><d:propstat><d:prop>{prop}</d:prop>
          <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>""".encode())

    do_PROPFIND = do_REPORT = do_GET = do_DELETE = do_PUT = do_OPTIONS = read_calendar


server = ThreadingHTTPServer(("0.0.0.0", 443), Dav)
tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
tls.load_cert_chain("/tls/cert.pem", "/tls/key.pem")
server.socket = tls.wrap_socket(server.socket, server_side=True)
server.serve_forever()
