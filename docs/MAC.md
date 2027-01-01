# RigControl on a Mac

Needs: .NET 11 SDK, .NET 8 runtime (for the tests), Node 24, Apple's command line tools. Apple silicon.

    tools/mac/build-app.sh        makes artifacts/RigControl.app
    artifacts/RigControl.app/Contents/MacOS/RigControl --smoke        opens the window, checks it, closes it

- Works on: Overview (chip, load, memory, graphics load, temperature, fan speed), lighting (OpenRGB server and network
  lights), Discord status (own statuses, running programs, the song in Music or Spotify, installed games, the app in
  front), Audio (a soundboard with hotkeys, an equaliser), the 3D printer page.
- The song comes from the players' scripting interface; macOS asks once per player. Games come from Steam's and Epic's
  lists, apps in Applications that call themselves games, and the user's folders. A window's title is never read.
- "Watching" is Apple's TV app only, asked the same way as the song. Home videos are never shown. For streamed shows the TV
  app gives no title (it says "stopped"); the card then says only "Apple TV", while the app plays sound.
- The soundboard plays on the Mac's own output. It is not mixed into the microphone: that needs a separate audio
  driver. Hotkeys use macOS's hotkey list and need no permission.
- The equaliser (ten bands, 12 dB up or down) changes what the Mac plays on its current output, through a Core Audio
  process tap: macOS 14.2 or later, no driver. macOS asks once for "System Audio Recording"; nothing is kept. It takes
  over only after sound has really arrived, so a refused permission never silences the Mac, and macOS puts the sound
  back when RigControl ends. RigControl's own sounds are left out. On outputs with several streams only the first is changed.
- Overview reads as a normal user and never sets a fan. macOS gives one temperature for the whole chip; power and clock
  speed are left out, because macOS does not give them to a normal program. The temperature and fan calls are not
  documented by Apple: where they are missing, that reading is left out. Seen on one Mac mini (M6) only.
- Not there: setting fans, NVIDIA, recording, the browser extension (so nothing watched in a browser), drivers, BIOS, CPU, health, phone link, slicing models, and the
  printer camera on printers whose video needs FFmpeg.
- Settings are in `~/Library/Application Support/RigControl`, logs in `~/Library/Logs/RigControl`.
- Discord status needs `private/discord-ids.json` when building (README, "Building from source").
- The signature is ad hoc: good for the Mac it was built on. A release needs a Developer ID certificate (Apple Developer
  membership), the hardened runtime with the `com.apple.security.cs.allow-jit` entitlement, and Apple's notarisation.
