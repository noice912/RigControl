# RigControl on a Mac

Needs: .NET 11 SDK, .NET 8 runtime (for the tests), Node 24, Apple's command line tools. Apple silicon.

    tools/mac/build-app.sh        makes artifacts/RigControl.app
    artifacts/RigControl.app/Contents/MacOS/RigControl --smoke        opens the window, checks it, closes it

- Works on: lighting (OpenRGB server and network lights), Discord status, the 3D printer page.
- Not there: sensors, fans, NVIDIA, recording, audio, drivers, BIOS, CPU, health, phone link, slicing models, and the
  printer camera on printers whose video needs FFmpeg.
- Settings are in `~/Library/Application Support/RigControl`, logs in `~/Library/Logs/RigControl`.
- Discord status needs `private/discord-ids.json` when building (README, "Building from source").
- The signature is ad hoc: good for the Mac it was built on. A release needs a Developer ID certificate (Apple Developer
  membership), the hardened runtime with the `com.apple.security.cs.allow-jit` entitlement, and Apple's notarisation.
