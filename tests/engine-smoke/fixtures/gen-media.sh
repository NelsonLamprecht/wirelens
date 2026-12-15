#!/usr/bin/env bash
# Generates the synthetic media fixtures (20 s, 720p test pattern + sine tone).
# usage: gen-media.sh WWW_DIR [TLS_PORT]
set -euo pipefail
WWW=$(realpath -m "${1:?usage: gen-media.sh WWW_DIR [TLS_PORT]}")
TLS_PORT=${2:-9443}
mkdir -p "$WWW"/{hls_ts,hls_fmp4,dash_timeline,dash_number,dash_drm,hls_enc,hls_single,sabr_webm}

SRC=(-f lavfi -i testsrc2=size=1280x720:rate=30:duration=20 -f lavfi -i sine=frequency=440:duration=20)
ENC=(-c:v libx264 -preset ultrafast -g 60 -keyint_min 60 -sc_threshold 0 -pix_fmt yuv420p -c:a aac -b:a 128k)
FC="[0:v]split=2[a][b];[a]scale=1280:720[v0];[b]scale=640:360[v1]"
FF=(ffmpeg -hide_banner -loglevel error -y)
logs=$(mktemp -d)
pids=(); names=()
run() { local name=$1; shift; "$@" >"$logs/$name.log" 2>&1 & pids+=($!); names+=("$name"); }

# HLS TS: 2 muxed variants
run hls_ts "${FF[@]}" "${SRC[@]}" -filter_complex "$FC" -map "[v0]" -map "[v1]" -map 1:a -map 1:a "${ENC[@]}" \
  -b:v:0 2500k -b:v:1 600k -f hls -hls_time 2 -hls_playlist_type vod -master_pl_name master.m3u8 \
  -var_stream_map "v:0,a:0 v:1,a:1" -hls_segment_filename "$WWW/hls_ts/v%v_%03d.ts" "$WWW/hls_ts/v%v.m3u8"

# HLS fMP4: video variants + separate audio group
run hls_fmp4 "${FF[@]}" "${SRC[@]}" -filter_complex "$FC" -map "[v0]" -map "[v1]" -map 1:a "${ENC[@]}" \
  -b:v:0 2500k -b:v:1 600k -f hls -hls_time 2 -hls_playlist_type vod -hls_segment_type fmp4 \
  -hls_fmp4_init_filename "init_%v.mp4" -master_pl_name master.m3u8 \
  -var_stream_map "v:0,agroup:aud v:1,agroup:aud a:0,agroup:aud" \
  -hls_segment_filename "$WWW/hls_fmp4/s%v_%03d.m4s" "$WWW/hls_fmp4/p%v.m3u8"

# DASH with SegmentTimeline / with $Number$
for mode in timeline number; do
  tl=1; [ "$mode" = number ] && tl=0
  run dash_$mode "${FF[@]}" "${SRC[@]}" -filter_complex "$FC" -map "[v0]" -map "[v1]" -map 1:a "${ENC[@]}" \
    -b:v:0 2500k -b:v:1 600k -f dash -seg_duration 2 -use_template 1 -use_timeline "$tl" \
    -adaptation_sets "id=0,streams=v id=1,streams=a" "$WWW/dash_$mode/manifest.mpd"
done

# WebM segments (VP9 + Opus) for the SABR fixture, at low resolution because VP9 is slow to encode
run sabr_webm "${FF[@]}" "${SRC[@]}" -map 0:v -map 1:a -vf scale=320:180 -c:v libvpx-vp9 -deadline realtime -cpu-used 8 \
  -b:v 300k -g 60 -keyint_min 60 -c:a libopus -f dash -seg_duration 2 -dash_segment_type webm \
  -init_seg_name 'init-stream$RepresentationID$.webm' -media_seg_name 'chunk-stream$RepresentationID$-$Number%05d$.webm' \
  -adaptation_sets "id=0,streams=v id=1,streams=a" "$WWW/sabr_webm/manifest.mpd"

# Progressive MP4
run clip "${FF[@]}" "${SRC[@]}" "${ENC[@]}" -movflags +faststart "$WWW/clip.mp4"

# AES-128 encrypted HLS (key served over HTTPS by the media server)
openssl rand 16 > "$WWW/hls_enc/k.key"
printf '%s\n%s\n%s\n' "https://localhost:$TLS_PORT/hls_enc/k.key" "$WWW/hls_enc/k.key" \
  "$(openssl rand -hex 16)" > "$logs/keyinfo"
run hls_enc "${FF[@]}" "${SRC[@]}" "${ENC[@]}" -f hls -hls_time 2 -hls_playlist_type vod \
  -hls_key_info_file "$logs/keyinfo" -hls_segment_filename "$WWW/hls_enc/e%03d.ts" "$WWW/hls_enc/index.m3u8"

# HLS single file with byte ranges
run hls_single "${FF[@]}" "${SRC[@]}" "${ENC[@]}" -f hls -hls_time 2 -hls_playlist_type vod \
  -hls_flags single_file "$WWW/hls_single/index.m3u8"

rc=0
for i in "${!pids[@]}"; do
  if ! wait "${pids[$i]}"; then echo "gen-media: ${names[$i]} failed:" >&2; cat "$logs/${names[$i]}.log" >&2; rc=1; fi
done
[ $rc -eq 0 ] || exit $rc

# DRM-flagged DASH: copy of dash_timeline with a ContentProtection element
cp -r "$WWW/dash_timeline/." "$WWW/dash_drm/"
python3 - "$WWW/dash_drm/manifest.mpd" <<'PY'
import sys
p = sys.argv[1]
s = open(p, encoding="utf-8").read()
cp = '<ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc"/>\n\t\t\t'
assert "<Representation" in s
s = s.replace("<Representation", cp + "<Representation", 1)
open(p, "w", encoding="utf-8").write(s)
PY
rm -rf "$logs"
echo "gen-media: done"
