#!/usr/bin/env python3
"""HTTPS static file server with Range support and media content types, plus a fake SABR endpoint."""
import argparse, json, os, re, ssl
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer

import sabr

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

    def do_POST(self):
        """POST /videoplayback: the JSON body lists the UMP parts to send (see sabr.build)."""
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        body = sabr.build(ROOT, request["parts"])
        if request.get("cut"):
            body = body[:-request["cut"]]
        self.send_response(200)
        self.send_header("Content-Type", "application/vnd.yt-ump")
        self.send_header("Transfer-Encoding", "chunked")
        self.end_headers()
        # Odd chunk sizes, so parts (and the integers in their headers) are split across reads.
        pos, sizes = 0, [1, 2, 3, 5, 7, 1, 4099, 13, 65537]
        while pos < len(body):
            chunk = body[pos:pos + sizes[0]]
            sizes.append(sizes.pop(0))
            self.wfile.write(b"%x\r\n%s\r\n" % (len(chunk), chunk))
            self.wfile.flush()
            pos += len(chunk)
        self.wfile.write(b"0\r\n\r\n")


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
