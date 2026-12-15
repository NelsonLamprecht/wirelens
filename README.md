# wirelens

[![Build](https://github.com/NelsonLamprecht/wirelens/actions/workflows/build.yml/badge.svg)](https://github.com/NelsonLamprecht/wirelens/actions/workflows/build.yml)

A small proxy-based network monitor for Windows, built with C#, .NET 11 and WinUI 3. It can also
capture streaming video as it plays, so you can review and save it.

wirelens sets itself as the Windows system proxy and lists every HTTP(S) request your PC makes.
Click a row to see its request and response headers, a decoded body (gzip and Brotli are unpacked,
JSON is pretty-printed, images are previewed), and the raw message. It has no rules, scripting,
breakpoints or request editing.

## Features

- **Capture**: one toggle points the Windows system proxy at wirelens and restores your
  previous settings when you turn it off or close the app. If wirelens crashes, the next
  launch restores the settings.
- **Session list**: shows #, result, HTTP/HTTPS/tunnel icon, method, host, path, content type,
  size, time and **the process that made the request** (e.g. `chrome:1234`). Errors are red,
  4xx responses amber.
- **Filter box**: matches URL, method, status, type or process name. Right-click a row to copy
  its URL or show only that host.
- **Inspector**: Headers / Body / Raw tabs for both the request and the response. Large and
  streaming bodies are forwarded in full; up to 16 MB of each is kept for viewing.
- **Decrypt HTTPS (optional)**: off by default. While it's off, HTTPS connections appear as
  tunnels that show only the host. To turn it on, wirelens asks you to trust a root certificate
  generated on your PC. You can remove that certificate from the **Certificate** menu.
- Handles keep-alive, chunked transfer, `Expect: 100-continue`, server-sent events and other
  streaming responses, and WebSockets (shown as a session with byte counts).

## Media tab: review and save video

Switch to the **Media** tab to see video and audio that passed through the proxy while it played,
grouped into one entry per video.

- **Formats:** HLS (`.m3u8`, TS or fMP4 segments, byte-range playlists, live playlists), MPEG-DASH
  (`.mpd`, using SegmentTemplate with a timeline or numbered segments, or SegmentList), SABR
  (YouTube's own protocol), and plain media files (MP4, WebM, MP3…) including ones downloaded in byte
  ranges.
- **Each entry shows** a thumbnail, the page it came from, each quality level, and how much was
  captured.
- **Preview** plays what was captured inside the app. **Save video** rebuilds it and saves one MP4
  (or MKV/WebM) to `Videos\wirelens`, without re-encoding.
- **Only what was played is captured.** If you skipped part of a video, that part is missing; the
  app says how many segments are missing, and the saved file jumps over them. Play the whole video
  to save the whole thing.
- **Quality switching:** players change quality as bandwidth changes. wirelens picks the most
  complete quality automatically, or you can choose one under *Video quality*.
- **Protected video is never saved.** Streams with DRM or encryption (Netflix, Disney+, most paid
  services, and HLS with `EXT-X-KEY`) are marked **Protected** and can't be previewed or saved.
  wirelens doesn't decrypt them.
- Captured pieces are cached in `%LOCALAPPDATA%\wirelens\media-cache`, up to 8 GB. The cache is
  deleted when wirelens closes, and **Clear captured** frees it sooner. Saved videos are kept.

Media capture needs **Decrypt HTTPS** turned on, since almost all video is served over HTTPS.
Only save videos you're allowed to keep. Many sites' terms forbid downloading their streams.

### ffmpeg (recommended)

wirelens uses [ffmpeg](https://ffmpeg.org) to combine separate video and audio tracks into one
MP4, convert HLS `.ts` to MP4, and make thumbnails. Install it with:

```powershell
winget install Gyan.FFmpeg
```

Then restart wirelens. It finds ffmpeg on your PATH or in the usual winget, Scoop and Chocolatey
folders, or you can set the path under **Media → Settings**. Without ffmpeg, videos are still
saved, but video and audio may come out as two files, and there are no thumbnails.

### Limits

- Live DASH streams and multi-period DASH (for example, streams with server-inserted ads) aren't
  supported yet. Only the first period is tracked.
- **YouTube (SABR):**
  - Start capturing before you open the video. YouTube describes each video only once, when it starts
    loading; if wirelens missed that, it asks you to reload the page.
  - Pick a fixed quality in the player. On *Auto*, quality changes split the video across several
    tracks, and a saved file contains only one of them.
  - Videos are named by their YouTube id, because the stream doesn't contain the title. Ads can appear
    as entries of their own.
  - Live streams aren't supported.
  - YouTube doesn't document SABR and can change it at any time.
- Some other sites deliver video in their own formats too, which may show up as many small fragments
  rather than one video, or not at all.

## Requirements

- Windows 10 version 1809 or later, or Windows 11
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (the repo's `global.json` asks for 11.0.100 or a later 11.0 feature band)
- Optional: Visual Studio 2026 with the **WinUI application development** workload
  (Visual Studio 2022 can't build .NET 11 projects). You only need it for the designer or debugger.

## Build and run

**Visual Studio:** open `Wirelens.sln`, set **Wirelens.App** as the startup project, choose
`x64` (or `ARM64`), and press F5.

**Command line:**

```powershell
dotnet run --project src\Wirelens.App
# on an ARM64 PC:
dotnet run --project src\Wirelens.App -p:Platform=ARM64
```

**Standalone build:** this produces a folder you can copy anywhere and run `wirelens.exe` from.
The Windows App SDK is bundled, so nothing needs to be installed.

```powershell
dotnet publish src\Wirelens.App -c Release -p:Platform=x64 -o publish
```

**Releases:** each version is on the repository's **Releases** page as
`wirelens-<version>-win-x64.zip` and `wirelens-<version>-win-arm64.zip` (app plus the console
version in `cli\`), with a `SHA256SUMS.txt`. Versions follow [semantic versioning](https://semver.org).
To make one, run **Actions > Release > Run workflow** on `main` and choose `patch`, `minor` or
`major` (plus an optional pre-release label such as `beta.1`), or push a tag like `v1.2.3`. The
release is built, tested and smoke tested the same way as `main`.

**Prebuilt copies:** every pull request and every push to `main` is built on GitHub Actions for
x64 and ARM64, including the console version. Open the run under the repository's **Actions** tab
and download `wirelens-win-x64` (or `-arm64`) from **Artifacts**, unzip it, and run
`wirelens.exe`. Nothing needs to be installed. The x64 build is also launched on the build machine
as a smoke test: it checks that the app starts, sets and restores the system proxy, and passes
HTTP and HTTPS traffic. Its screenshots are in the `smoke-test-screenshots` artifact.

## Using it

1. Launch wirelens. Capture starts automatically. Open a website and the requests appear in the list.
2. HTTPS requests show as **tunnels** (closed padlock) that show only the host. To see inside them,
   click **Decrypt HTTPS** and accept the Windows certificate prompt. Decrypted requests have an
   open padlock.
3. Click **Capturing** to stop. Your previous proxy settings come back.

wirelens listens on `127.0.0.1:8877`, or the next free port if that one is taken. Apps that
ignore the system proxy can be pointed at that address by hand. Opening `http://127.0.0.1:8877/`
in a browser shows a status page with a link to download the root certificate.

### Command-line version

`src/Wirelens.Cli` is the same engine without a window. It logs each request to the console.

```powershell
dotnet run --project src\Wirelens.Cli -- --decrypt --bodies --system-proxy
# capture video while it runs; on Ctrl+C every captured video is saved to .\videos
dotnet run --project src\Wirelens.Cli -- --decrypt --system-proxy --media videos
```

## Good to know

- **Firefox** uses its own certificate store. If decrypted sites show certificate errors there, set
  `security.enterprise_roots.enabled` to `true` in `about:config`.
- **Certificate pinning**: some apps refuse any certificate except their own. With decryption on,
  their connections show as red "client rejected the TLS handshake" rows. With decryption off, they
  keep working as tunnels.
- **What isn't captured**: requests to `localhost` (Windows sends them direct), Windows services
  that use the separate WinHTTP proxy setting, and apps that ignore the system proxy.
- **Corporate proxies**: wirelens connects to servers directly. It doesn't forward through another
  proxy, so on networks that require one, sites won't load while capturing.
- **HTTP/2 and HTTP/3**: when decrypting, wirelens only offers HTTP/1.1 to the browser, so you see
  plain HTTP/1.1 requests. Browsers don't use HTTP/3 (QUIC) through a proxy.
- **zstd**: wirelens removes `zstd` from `Accept-Encoding` so servers fall back to gzip or Brotli,
  which it can decode for display.

## Security notes

- wirelens only accepts connections from this PC (`127.0.0.1`).
- The root certificate is created on first launch for your Windows user. Its private key is stored
  in `%LOCALAPPDATA%\wirelens` and encrypted with Windows DPAPI, so it can't be used on another
  account or PC. Use **Certificate → Remove from trusted roots** when you're done decrypting.
- Captured traffic is kept in memory only. The exception is video pieces, which are written to the
  media cache while wirelens runs and deleted when it closes.

## Project layout

```
src/Wirelens.Core   Proxy engine (cross-platform .NET 11, no dependencies)
  ProxyServer.cs         listener, HTTP/1.1 forwarding, CONNECT tunnels, TLS interception
  Http1.cs               message parsing and body relaying (Content-Length, chunked, until-close)
  CertificateAuthority   per-user root CA and on-the-fly host certificates
  WindowsSystemProxy     enable/restore the Windows proxy setting (with crash backup)
  WindowsProcessLookup   map a connection to the process that opened it
  BodyFormatter          decompression, charset handling, JSON pretty-printing, hex dump
  ResponseTap            hook that streams selected response bodies to a consumer
  Media/                 video capture: HLS, DASH and SABR/UMP parsers, segment/range tracks,
                         MediaLibrary (grouping, coverage, protection detection), ffmpeg export
src/Wirelens.App    WinUI 3 desktop app (unpackaged, Mica, Fluent controls)
src/Wirelens.Cli    Console version of the same engine
```

## Contributing

- **Code style is enforced by the build.** `.editorconfig` makes missing braces, a statement on the
  same line as its `if`/`for`/`while`, and formatting differences build errors, and the built-in
  .NET analyzers run at the *Recommended* level with findings as errors. Run `dotnet format` to fix
  most style errors automatically.
- **Engine tests:** `tests/engine-smoke/run.sh` (Linux or WSL, with ffmpeg, python3, openssl and
  curl) runs real HTTP, HTTPS and video traffic through the proxy. CI runs it on every pull request,
  alongside the Windows build and app smoke test.
- Report security problems privately; see [SECURITY.md](SECURITY.md).

## License

Copyright (C) 2026 Nelson Lamprecht

wirelens is free software: you can redistribute it and/or modify it under the terms of the
GNU General Public License as published by the Free Software Foundation, either version 3 of the
License, or (at your option) any later version. It is distributed in the hope that it will be
useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS
FOR A PARTICULAR PURPOSE. See [LICENSE](LICENSE) for the full text.

**Additional permission under GNU GPL version 3 section 7:** If you modify this program, or any
covered work, by linking or combining it with the Windows App SDK (or a modified version of it),
containing parts covered by the terms of the Microsoft Software License Terms, the licensors of
this program grant you additional permission to convey the resulting work. wirelens's published
builds include Windows App SDK components for this reason. ffmpeg is not included; if you use it,
it stays under its own license.

The SABR support is based on the protocol work in
[PipePipeExtractor](https://github.com/InfinityLoop1308/PipePipeExtractor) (GPL-3.0) and
[googlevideo](https://github.com/LuanRT/googlevideo) (MIT, Copyright (c) 2024 LuanRT).
