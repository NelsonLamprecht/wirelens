# Engine smoke tests

Self-contained end-to-end tests for the wirelens engine (`src/Wirelens.Cli`). Run:

    tests/engine-smoke/run.sh

Prerequisites: .NET SDK, ffmpeg + ffprobe, python3, openssl, curl (and `sudo` unless root).

What `run.sh` does
- creates a temp work dir and a throwaway test CA + `localhost` server certificate, and installs the CA into
  the system store (`/usr/local/share/ca-certificates`, `update-ca-certificates`) so the proxy trusts the
  fixture HTTPS server; the CA is removed again on exit;
- generates 20 s media fixtures with ffmpeg (HLS TS, HLS fMP4, DASH timeline/number, MP4, AES-128 HLS,
  byte-range HLS, DRM-flagged DASH, WebM segments) via `fixtures/gen-media.sh`;
- publishes the CLI (`dotnet publish`, no TFM hardcoded) and starts the fixture servers
  (`fixtures/server.py` HTTP :9001, `fixtures/media_server.py` HTTPS :9443, which also answers like
  YouTube's SABR endpoint using `fixtures/sabr.py`) and
  `wirelens --decrypt --media <dir>` on :8877, waiting for readiness by polling;
- checks (each prints PASS/FAIL; exit status is non-zero if any fail):
  - HTTP through the proxy: plain, gzip JSON, chunked, connection-close, 5 MB md5, POST (Content-Length and
    chunked, 300 KB), HEAD, 204;
  - status page ("wirelens is running") and `/wirelensRoot.cer` (DER);
  - HTTPS decryption with the wirelens root CA (byte-identical download) and rejection without it;
  - 100 parallel mixed HTTP/HTTPS requests;
  - media: `fixtures/player.py` simulates players, then SIGINT makes wirelens save the captured videos;
    `check_media.py` asserts 8 saved files, 3 skipped as protected, 2 as unsupported (SABR live and SABR
    joined late), durations about 14/20/20/8/20/20/20/16 s (+-1 s), video+audio in each file, audio/video
    sync in the one that starts mid-video, and error-free decode.
- kills every background process on exit (also on failure/Ctrl+C).

Logs (CLI, servers, publish, player) and the saved videos are written to `tests/engine-smoke/out/` (git-ignored).

Configuration via env: `PROXY_PORT` (8877), `HTTP_PORT` (9001), `TLS_PORT` (9443), `OUT_DIR`, `KEEP_WORK=1`.
The ports must be free. The CLI creates/uses its root CA in `${XDG_DATA_HOME:-~/.local/share}/wirelens/`.
The script unsets proxy and `SSL_CERT_*` environment variables so ambient settings cannot interfere.
