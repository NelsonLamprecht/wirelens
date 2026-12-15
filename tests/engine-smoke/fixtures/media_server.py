#!/usr/bin/env python3
"""HTTPS static file server with Range support and media content types."""
import argparse, os, re, ssl
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer

TYPES = {".m3u8": "application/vnd.apple.mpegurl", ".ts": "video/mp2t", ".m4s": "video/iso.segment",
         ".mpd": "application/dash+xml", ".mp4": "video/mp4", ".m4a": "audio/mp4",
         ".key": "application/octet-stream"}
ROOT = "www"


class H(SimpleHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def translate_path(self, path):
        rel = os.path.normpath("/" + path.split("?")[0]).lstrip("/")  # no path traversal
        return os.path.join(ROOT, rel)

    def do_GET(self):
        p = self.translate_path(self.path)
        if not os.path.isfile(p):
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        with open(p, "rb") as f:
            data = f.read()
        ctype = TYPES.get(os.path.splitext(p)[1], "application/octet-stream")
        m = re.match(r"bytes=(\d+)-(\d*)", self.headers.get("Range", ""))
        if m:
            s = int(m.group(1))
            e = int(m.group(2)) if m.group(2) else len(data) - 1
            e = min(e, len(data) - 1)
            self.send_response(206)
            self.send_header("Content-Range", f"bytes {s}-{e}/{len(data)}")
            body = data[s:e + 1]
        else:
            self.send_response(200)
            body = data
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Accept-Ranges", "bytes")
        self.end_headers()
        self.wfile.write(body)


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=9443)
    ap.add_argument("--root", required=True, help="directory to serve")
    ap.add_argument("--cert", required=True)
    ap.add_argument("--key", required=True)
    a = ap.parse_args()
    ROOT = a.root
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(a.cert, a.key)
    srv = ThreadingHTTPServer(("127.0.0.1", a.port), H)
    srv.daemon_threads = True
    srv.socket = ctx.wrap_socket(srv.socket, server_side=True)
    print("media server up on 127.0.0.1:%d" % a.port, flush=True)
    srv.serve_forever()
