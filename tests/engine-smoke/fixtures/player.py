#!/usr/bin/env python3
"""Simulates video players fetching media through wirelens (HTTPS, decrypted).

Configuration (environment variables):
  WL_PROXY  proxy URL            (default http://127.0.0.1:8877)
  WL_CA     path to wirelens root CA PEM (required)
  WL_BASE   base URL of the media server (default https://localhost:9443/)
  WL_WWW    local directory served by the media server (required; used for clip.mp4 size)
"""
import json, os, re, ssl, sys, urllib.request

PROXY = os.environ.get("WL_PROXY", "http://127.0.0.1:8877")
CA = os.environ.get("WL_CA")
B = os.environ.get("WL_BASE", "https://localhost:9443/")
WWW = os.environ.get("WL_WWW")
if not CA or not WWW:
    sys.exit("player.py: WL_CA and WL_WWW must be set")

ctx = ssl.create_default_context(cafile=CA)
opener = urllib.request.build_opener(urllib.request.ProxyHandler({"https": PROXY, "http": PROXY}),
                                     urllib.request.HTTPSHandler(context=ctx))


def get(path, page, rng=None):
    req = urllib.request.Request(B + path, headers={"Referer": B + "watch/" + page})
    if rng:
        req.add_header("Range", f"bytes={rng[0]}-{rng[1]}")
    with opener.open(req, timeout=60) as r:
        return r.read()


def sabr(parts, cut=0):
    """One SABR exchange. YouTube's player also POSTs, and its Referer is only the site's address."""
    req = urllib.request.Request(B + "videoplayback?sabr=1", json.dumps({"parts": parts, "cut": cut}).encode(),
                                 {"Referer": B, "Content-Type": "application/json"})
    with opener.open(req, timeout=60) as r:
        return r.read()


def uris(text):
    return [l for l in text.splitlines() if l and not l.startswith("#")]


# 1. HLS TS: start at 360p for 3 segments, switch to 720p for the rest (ABR)
get("hls_ts/master.m3u8", "abr-test-ts")
low = uris(get("hls_ts/v1.m3u8", "abr-test-ts").decode())
high = uris(get("hls_ts/v0.m3u8", "abr-test-ts").decode())
for s in low[:3]:
    get("hls_ts/" + s, "abr-test-ts")
for s in high[3:]:
    get("hls_ts/" + s, "abr-test-ts")
# 2. HLS fMP4 with separate audio: watch everything at 720p
get("hls_fmp4/master.m3u8", "fmp4-movie")
v = get("hls_fmp4/p0.m3u8", "fmp4-movie").decode()
a = get("hls_fmp4/p2.m3u8", "fmp4-movie").decode()
for text in (v, a):
    init = re.search(r'#EXT-X-MAP:URI="([^"]+)"', text).group(1)
    get("hls_fmp4/" + init, "fmp4-movie")
    for s in uris(text):
        get("hls_fmp4/" + s, "fmp4-movie")
# 3. DASH timeline: everything, high quality video + audio
get("dash_timeline/manifest.mpd", "dash-timeline-clip")
for rep, n in (("0", 10), ("2", 10)):
    get(f"dash_timeline/init-stream{rep}.m4s", "dash-timeline-clip")
    for i in range(1, n + 1):
        get(f"dash_timeline/chunk-stream{rep}-{i:05d}.m4s", "dash-timeline-clip")
# 4. DASH $Number$: user watched only the first 8 seconds, at low quality
get("dash_number/manifest.mpd", "dash-number-clip")
for rep in ("1", "2"):
    get(f"dash_number/init-stream{rep}.m4s", "dash-number-clip")
    for i in range(1, 5):
        get(f"dash_number/chunk-stream{rep}-{i:05d}.m4s", "dash-number-clip")
# 5. Progressive MP4 in 512 KB ranges, whole file
size = os.path.getsize(os.path.join(WWW, "clip.mp4"))
off = 0
while off < size:
    get("clip.mp4", "progressive-full", (off, min(off + 524287, size - 1)))
    off += 524288
# 6. Encrypted HLS: playlist, key and segments
get("hls_enc/index.m3u8", "secret-stream")
get("hls_enc/k.key", "secret-stream")
for i in range(3):
    get(f"hls_enc/e{i:03d}.ts", "secret-stream")
# 7. HLS single file with byte ranges
t = get("hls_single/index.m3u8", "byterange-hls").decode()
for m in re.finditer(r"#EXT-X-BYTERANGE:(\d+)@(\d+)", t):
    n, o = int(m.group(1)), int(m.group(2))
    get("hls_single/index.ts", "byterange-hls", (o, o + n - 1))
# 8. DRM-flagged DASH
get("dash_drm/manifest.mpd", "drm-movie")
get("dash_drm/init-stream0.m4s", "drm-movie")
get("dash_drm/chunk-stream0-00001.m4s", "drm-movie")


# 9. SABR, MP4: the whole video, audio and video interleaved
def mp4(stream, itag, *seqs, **kw):
    return [{"video": "sabrFull-01", "dir": "dash_timeline", "stream": stream, "itag": itag, "seq": n, **kw} for n in seqs]


def described(video, itag, mime, count=10):
    return {"format": {"video": video, "itag": itag, "ms": 20000, "count": count, "mime": mime}}


video_mp4 = described("sabrFull-01", 136, 'video/mp4; codecs="avc1.64001f"')
audio_mp4 = described("sabrFull-01", 140, 'audio/mp4; codecs="mp4a.40.2"')
sabr([video_mp4, audio_mp4, {"segments": mp4(0, 136, 0, 1) + mp4(2, 140, 0, 1, 2, 3)}])
sabr([{"segments": mp4(0, 136, 2, gzip=True) + mp4(2, 140, 4)}, {"segments": mp4(0, 136, 3)}])
# The player seeks: the response stops inside segment 5, which is then requested again along with one it already had.
sabr([{"segments": mp4(0, 136, 4)}, {"segments": mp4(0, 136, 5)}], cut=5000)
sabr([{"segments": mp4(0, 136, 4, 5, 6, 7) + mp4(2, 140, 5, 6, 7, 8, 9, 10)}])
# A page reload describes the formats again.
sabr([video_mp4, audio_mp4, {"segments": mp4(0, 136, 0, 8, 9, 10)}])


# 10. SABR, WebM: resumed mid-video, so audio (from 4 s) and video (from 8 s) start at different times
def webm(stream, itag, *seqs):
    return [{"video": "sabr_Middle", "dir": "sabr_webm", "ext": "webm", "stream": stream, "itag": itag, "seq": n} for n in seqs]


sabr([described("sabr_Middle", 247, 'video/webm; codecs="vp9"'), described("sabr_Middle", 251, 'audio/webm; codecs="opus"'),
      {"segments": webm(0, 247, 0, 5, 6, 7, 8, 9, 10) + webm(1, 251, 0, 3, 4, 5, 6, 7, 8, 9, 10)}])
# 11. SABR with DRM
sabr([described("sabrDrm", 243, 'video/webm; codecs="vp9"'),
      {"segments": [{"video": "sabrDrm", "itag": 243, "seq": 0, "drm_init": True}]}])
# 12. SABR live stream
sabr([{"live": "sabrLive"}])
# 13. SABR where capture started after the formats were described
sabr([{"segments": [{**s, "video": "sabrLate"} for s in mp4(0, 136, 4, 5)]}])
print("player done")
