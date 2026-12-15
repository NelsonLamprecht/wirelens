#!/usr/bin/env python3
"""Plain HTTP test server for the wirelens engine smoke tests.

Endpoints: /hello, /json-gzip, /chunked, /close, /big (5 MB of 'x'), /headers,
/204, HEAD (Content-Length 12345, no body), POST (any path) with
Content-Length or Transfer-Encoding: chunked -> "received N bytes".
"""
import argparse, gzip, json, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def send_body(self, body, ctype="text/plain", extra=None):
        self.send_response(200)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        p = self.path
        if p.startswith("/hello"):
            self.send_body(b"hello world\n")
        elif p == "/json-gzip":
            body = gzip.compress(json.dumps({"name": "wirelens", "items": [1, 2, 3],
                                             "nested": {"ok": True, "emoji": "✓"}}).encode())
            self.send_body(body, "application/json; charset=utf-8", {"Content-Encoding": "gzip"})
        elif p == "/chunked":
            self.send_response(200)
            self.send_header("Content-Type", "text/plain")
            self.send_header("Transfer-Encoding", "chunked")
            self.end_headers()
            for part in [b"first ", b"second ", b"third\n"]:
                self.wfile.write(b"%X\r\n%s\r\n" % (len(part), part))
                self.wfile.flush()
                time.sleep(0.3)
            self.wfile.write(b"0\r\n\r\n")
        elif p == "/close":
            self.wfile.write(b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\nbody until close\n")
            self.wfile.flush()
            self.close_connection = True
        elif p == "/big":
            self.send_body(b"x" * (5 * 1024 * 1024), "application/octet-stream")
        elif p == "/headers":
            self.send_body(json.dumps(dict(self.headers)).encode(), "application/json")
        elif p == "/204":
            self.send_response(204)
            self.end_headers()
        else:
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.end_headers()

    def do_HEAD(self):
        self.send_response(200)
        self.send_header("Content-Length", "12345")
        self.end_headers()

    def do_POST(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            data = b""
            while True:
                size = int(self.rfile.readline().split(b";")[0], 16)
                if size == 0:
                    self.rfile.readline()
                    break
                data += self.rfile.read(size)
                self.rfile.readline()
        else:
            data = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        self.send_body(b"received %d bytes" % len(data))


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=9001)
    ap.add_argument("--host", default="127.0.0.1")
    a = ap.parse_args()
    srv = ThreadingHTTPServer((a.host, a.port), H)
    srv.daemon_threads = True
    print("http server up on %s:%d" % (a.host, a.port), flush=True)
    srv.serve_forever()
