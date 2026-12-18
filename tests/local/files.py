"""Fake signed download endpoint for the private Docker test network."""
from pathlib import Path
import ssl
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

IMAGE = Path("/fixture.png").read_bytes()
DATA = bytes(range(256)) * 5000
LIMIT = 10 * 1024 * 1024


class Download(BaseHTTPRequestHandler):
    delayed = 0
    lock = threading.Lock()

    def log_message(self, *args):
        pass

    def do_GET(self):
        if any(self.headers.get(h) for h in ("Authorization", "X-Api-Key", "Cookie", "X-Admin-Token")):
            return self.send_error(403)
        if not self.path.endswith("?signature=lab-secret-marker"):
            return self.send_error(403)
        path = self.path.split("?")[0]
        if path == "/slow":
            self.send_response(200)
            self.send_header("Content-Length", "100")
            self.end_headers()
            self.wfile.write(b"x")
            with Download.lock:
                Download.delayed += 1
            time.sleep(35)
            return
        if path == "/started":
            self.send_response(200)
            self.end_headers()
            self.wfile.write(str(Download.delayed).encode())
            return
        if path == "/redirect":
            self.send_response(302)
            self.send_header("Location", "/original?signature=lab-secret-marker")
            self.end_headers()
            return
        if path == "/expired":
            return self.send_error(403)
        body = {"/image": IMAGE, "/original": DATA, "/fallback": b"fallback", "/empty": b"",
                "/unnamed": b"unnamed", "/partial": b"incomplete"}.get(path)
        self.send_response(206 if path == "/partial" else 200)
        self.send_header("Content-Type", "image/png" if path == "/image" else "application/octet-stream")
        if path == "/fallback":
            self.send_header("Content-Disposition", 'attachment; filename="fallback.bin"')
        if path != "/unbounded":
            self.send_header("Content-Length", str(len(body) if body is not None else LIMIT + 1))
        self.end_headers()
        try:
            if body is not None:
                self.wfile.write(body)
            elif path == "/unbounded":
                for _ in range(11):
                    self.wfile.write(bytes(1024 * 1024))
        except OSError:
            pass


server = ThreadingHTTPServer(("0.0.0.0", 443), Download)
ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ctx.load_cert_chain("/tls/cert.pem", "/tls/key.pem")
server.socket = ctx.wrap_socket(server.socket, server_side=True)
server.serve_forever()
