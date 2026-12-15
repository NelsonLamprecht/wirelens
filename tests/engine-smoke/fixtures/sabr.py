"""Builds UMP bodies like the ones YouTube's SABR protocol returns, from DASH segments on disk."""
import gzip, os


def ump_int(n):
    """UMP integer: the leading 1 bits of the first byte give the length; the rest is little-endian."""
    if n < 1 << 7:
        return bytes([n])
    if n < 1 << 14:
        return bytes([0x80 | n & 0x3F, n >> 6])
    if n < 1 << 21:
        return bytes([0xC0 | n & 0x1F]) + (n >> 5).to_bytes(2, "little")
    if n < 1 << 28:
        return bytes([0xE0 | n & 0x0F]) + (n >> 4).to_bytes(3, "little")
    return b"\xF0" + n.to_bytes(4, "little")


def part(kind, payload):
    return ump_int(kind) + ump_int(len(payload)) + payload


def varint(n):
    out = bytearray()
    while n > 0x7F:
        out.append(n & 0x7F | 0x80)
        n >>= 7
    out.append(n)
    return bytes(out)


def message(*fields):
    """Protobuf message from (field number, int | str | bytes) pairs."""
    out = b""
    for number, value in fields:
        if isinstance(value, int):
            out += varint(number << 3) + varint(value)
        else:
            value = value.encode() if isinstance(value, str) else value
            out += varint(number << 3 | 2) + varint(len(value)) + value
    return out


def format_id(itag):
    return message((1, itag), (2, 1700000000000000 + itag))


# Just enough WebM for a video track that declares encryption (ContentEncodings > ContentEncoding > ContentEncryption).
def ebml(element_id, payload):
    return element_id + bytes([0x40 | len(payload) >> 8, len(payload) & 0xFF]) + payload


DRM_WEBM_INIT = ebml(b"\x1A\x45\xDF\xA3", b"") + ebml(b"\x18\x53\x80\x67", ebml(b"\x16\x54\xAE\x6B", ebml(
    b"\xAE", ebml(b"\x6D\x80", ebml(b"\x62\x40", ebml(b"\x50\x35", ebml(b"\x47\xE1", b"\x05")))))))


def segment_data(root, p):
    if p.get("drm_init"):
        return DRM_WEBM_INIT
    ext = p.get("ext", "m4s")
    name = f"init-stream{p['stream']}.{ext}" if p["seq"] == 0 else f"chunk-stream{p['stream']}-{p['seq']:05d}.{ext}"
    with open(os.path.join(root, p["dir"], name), "rb") as f:
        return f.read()


def build(root, parts):
    """parts: list of {"format": ...}, {"live": ...} or {"segments": [...]}.

    The segments of one entry are sent interleaved, in 64 KB pieces, as YouTube does with audio and video.
    """
    body = part(35, message((4, 0))) + part(58, message((1, 1)))  # next-request policy and protection status: ignored
    for p in parts:
        if "format" in p:
            f = p["format"]
            body += part(42, message((1, f["video"]), (2, format_id(f["itag"])), (3, f["ms"]), (4, f["count"]), (5, f["mime"])))
        elif "live" in p:
            body += part(31, message((3, 1234), (6, p["live"])))
        else:
            queues = []
            for header_id, s in enumerate(p["segments"]):
                data = segment_data(root, s)
                if s.get("gzip"):
                    data = gzip.compress(data)
                body += part(20, message(
                    (1, header_id), (2, s["video"]), (3, s["itag"]), (7, 1 if s.get("gzip") else 0),
                    (8, 1 if s["seq"] == 0 else 0), *([(9, s["seq"])] if s["seq"] else []),
                    (13, format_id(s["itag"])), (14, len(data))))
                queues.append((header_id, [data[i:i + 65536] for i in range(0, len(data), 65536)]))
            while queues:
                for header_id, pieces in list(queues):
                    if pieces:
                        body += part(21, bytes([header_id]) + pieces.pop(0))
                    else:
                        body += part(22, bytes([header_id]))
                        queues.remove((header_id, pieces))
    return body
