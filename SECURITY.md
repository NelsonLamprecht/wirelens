# Security policy

## Reporting a vulnerability

Please don't open a public issue for security problems. Report them privately through
GitHub: open the repository's **Security** tab and choose **Report a vulnerability**. You'll
get a response as soon as possible, and fixes are credited if you'd like.

## What's in scope

wirelens intercepts traffic on the computer it runs on, so these areas matter most:

- **The local root certificate.** wirelens creates a certificate authority per Windows user to
  decrypt HTTPS. Its private key is stored in `%LOCALAPPDATA%\wirelens` and protected with
  Windows DPAPI. Anything that could expose that key, let it be used from another account, or make
  wirelens trust a certificate it shouldn't is a security bug.
- **The proxy listener.** wirelens only accepts connections from this computer (`127.0.0.1`).
  A way for other machines to use it, or to make it forward traffic somewhere unintended, is a
  security bug.
- **System proxy handling.** wirelens changes and restores the Windows proxy setting. A way to
  leave it pointing somewhere unexpected is a security bug.
- **Media capture.** wirelens refuses to save DRM-protected or encrypted streams. A bypass of
  that is in scope.

Published builds are unsigned and come from this repository's GitHub Actions runs. Only run
builds from the official repository's `main` branch.
