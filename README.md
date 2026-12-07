# DoorCam

**Record your Ring doorbell on your own computer, without a Ring subscription.**

DoorCam runs on a Windows PC in your home. When someone rings or there's motion, it saves a short video clip and a thumbnail. You can watch your clips:
- in any browser on your home network
- in the DoorCam Android app, at home or away, using [Tailscale](https://tailscale.com) (free)

> DoorCam is an independent open-source project. It is not affiliated with, endorsed by, or sponsored by Ring or Amazon. It uses the unofficial [`ring-client-api`](https://github.com/dgreif/ring) library, so a change on Ring's side could break it until that library is updated.

## Features

- Records when someone rings or there's motion. Default clip length is 20 seconds, and the settings are tuned for battery doorbells.
- Web page and Android app: clip list, playback, star to keep, delete, download.
- **Live view** on demand. It connects straight to Ring over WebRTC, falls back to streaming through the PC, and stops on its own after a time limit.
- **Phone notifications** with a picture of the clip.
- **Tray app:** start or stop recording, open DoorCam, log in to Ring, open the recordings folder, start with Windows.
- Old clips are deleted automatically after 14 days by default. Starred clips are never deleted.
- Everything stays on your computer. Nothing is sent anywhere except to Ring itself.

## Install (Windows)

1. Download **`DoorCam-Setup.exe`** from the [latest release](../../releases/latest) and run it.
   - Windows SmartScreen may warn that the app is unrecognized, because it isn't code-signed. Click **More info → Run anyway**.
   - The installer puts DoorCam in your user folder, so it doesn't need admin rights. It asks for admin once, only if you leave **"Let my phone connect"** ticked; that adds a firewall rule for your home network and Tailscale.
   - It can also install **ffmpeg** for you with `winget`. DoorCam needs ffmpeg to save video.
2. Find the doorbell icon in the system tray. Right-click it and choose **Log in to Ring…**, then enter your Ring email, password and 2FA code. Only a login token is saved, never your password.
3. In the Ring app, make sure **Motion Alerts are turned on** for your doorbell. Those alerts are what start recordings.

Your settings, Ring login and recordings are stored in `%LOCALAPPDATA%\DoorCam`, separate from the program. Updating DoorCam won't touch them. Uninstalling asks whether to delete them.

### Tray icon

| Color | Meaning |
|---|---|
| 🟢 Green | Connected to Ring and watching |
| 🟠 Orange | Starting, or needs you to log in to Ring |
| 🔴 Red | Error (hover over the icon or open the menu for details) |
| ⚪ Grey | Server stopped |

## Android app

1. Download **`DoorCam.apk`** from the [latest release](../../releases/latest) and install it. Android will ask you to allow installs from your browser or file manager. Alternatively, open DoorCam on your PC → ⚙ Settings → **Download Android app** from your phone's browser.
2. On the PC, open DoorCam → ⚙ **Settings & phone pairing**, then scan the QR code with your phone's camera. That fills in the home address, the Tailscale address and the access key.
3. In the app's settings, tap **Allow alerts in background** so Android doesn't stop notifications.

**Away from home:** install Tailscale on the PC and on your phone, signed in to the same account, and keep it on. No router changes or port forwarding are needed.

## Settings

Open DoorCam → ⚙ to change these:

| Setting | Default | |
|---|---|---|
| Record rings / motion | on / on | |
| Clip length | 20 s | Longer clips use more doorbell battery |
| Motion cooldown | 45 s | Stops one visitor from triggering many clips |
| Skip motion below battery | 15 % | Rings still record |
| Live view limit | 120 s | |
| Notify on rings / motion | on / on | |
| Delete clips after | 14 days | 0 = keep forever. Starred clips are always kept. |

Advanced settings are in `%LOCALAPPDATA%\DoorCam\config.json`; restart DoorCam from the tray menu after editing:
- `port`: 8787 by default
- `clipsDir`: save videos somewhere else, e.g. `"D:\\DoorCam Clips"`
- `ffmpegPath`: use a specific ffmpeg

## Good to know

- Recordings start **2–5 seconds after** the event, because the stream only opens once Ring reports it.
- Battery doorbells use battery for every clip and every live view. Adjust clip length and cooldown to suit.
- You'll still want the Ring app for two-way talk and for device settings (Wi-Fi, motion zones).
- DoorCam runs while you're signed in to Windows. For a recorder PC that should run with nobody signed in, see *Headless mode* below.

## Building from source

Requirements: Windows, Node.js 20+, and for the Android app JDK 17 plus the Android SDK.

```powershell
cd server; npm install; cd ..
powershell -ExecutionPolicy Bypass -File windows\build.ps1 -Apk
```

This produces `dist\DoorCam-Setup.exe` and `dist\DoorCam.apk`. The build refuses to package personal files such as config, login tokens or recordings.

Run the server directly with:
- `npm start` in `server/`
- `npm run demo` to use a fake doorbell, so you can test without a Ring account

### Headless mode (no tray, runs at boot)

`server\install.ps1` sets DoorCam up as a background task that starts at boot under the SYSTEM account. Use it **instead of** the tray app, not alongside it.

## Project layout

- `server/`: the Node.js recorder, web UI and API
- `android/`: the Android app (Kotlin, no external dependencies)
- `windows/`: the tray app, the installer (C#, built with the compiler included in Windows) and the build script

## License

MIT. See [LICENSE](LICENSE) and [windows/THIRD-PARTY-NOTICES.txt](windows/THIRD-PARTY-NOTICES.txt).
