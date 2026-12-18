"""ALL-INKL-style DAV fixture. Docker-internal, synthetic credentials only."""
import hashlib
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


class Dav(BaseHTTPRequestHandler):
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
        href = ROOT
        if self.command == "PROPFIND":
            assert self.path == ROOT and self.headers["Depth"] == "0" and b"resourcetype" in body
            prop = "<d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Digest</d:displayname>"
        elif self.command == "REPORT":
            assert self.path == ROOT and b"calendar-query" in body
            href += "event.ics"
            prop = f"<c:calendar-data>{EVENT}</c:calendar-data>"
        else:
            assert self.path.startswith(ROOT) and self.path.endswith(".ics")
            data = resources.get(self.path)
            etag = '"' + md5(data.decode()) + '"' if data else None
            if self.command == "PUT":
                assert self.path != ROOT + "event.ics"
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

    do_PROPFIND = do_REPORT = do_GET = do_PUT = read_calendar


server = ThreadingHTTPServer(("0.0.0.0", 443), Dav)
tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
tls.load_cert_chain("/tls/cert.pem", "/tls/key.pem")
server.socket = tls.wrap_socket(server.socket, server_side=True)
server.serve_forever()
