# Install & smoke-test guide

This document covers building the installers from source, installing each artifact on a
clean machine, verifying integrity via SHA-256, and performing the INST-06 smoke-test
checklist on clean VMs.

---

## Contents

1. [Build prerequisites](#build-prerequisites)
2. [Building the installers](#building-the-installers)
3. [Artifact SHA-256 hashes](#artifact-sha-256-hashes)
4. [Installing each artifact](#installing-each-artifact)
5. [INST-06 smoke-test checklist](#inst-06-smoke-test-checklist)
6. [Pass/fail results table](#passfail-results-table)
7. [Troubleshooting](#troubleshooting)

---

## Build prerequisites

### Windows (produces `dist/Lanehop-Setup-x64.exe`)

| Prerequisite | Version | Notes |
|---|---|---|
| .NET SDK | 10.x | `dotnet --version` must report `10.x.xxx` |
| Inno Setup 6 | 6.x | Default install path: `C:\Program Files (x86)\Inno Setup 6\ISCC.exe` |
| PowerShell | 5.1+ | Included in Windows 10/11 |
| Internet access | — | `build-windows.ps1` downloads FFmpeg 8.1 LGPL shared DLLs on first run |

The script fetches a pinned BtbN FFmpeg 8.1 build automatically and verifies its checksum
(URL and SHA-256 are in `scripts/fetch-ffmpeg-win.ps1`). On subsequent runs it
skips the download if `avcodec-62.dll` is already present in `Desktop/ffmpeg/`.

### Linux (produces `.deb`, `.rpm`, `.tar.gz`)

> **Platform requirement:** `build-linux.sh` must run on a **native Linux x64 host**.
> It cannot cross-compile from Windows. A Docker container, WSL2 with native filesystem
> (not a Windows-mounted drive), or a bare-metal/VM Linux x64 machine all work.
> WSL2 on a Windows-mounted drive (`/mnt/c/...`) is known to break ELF execute bits.

| Prerequisite | Version | Install command |
|---|---|---|
| .NET SDK | 10.x | See [Microsoft docs](https://learn.microsoft.com/dotnet/core/install/linux) |
| Ruby | 2.6+ | `sudo apt install ruby` or `sudo dnf install ruby` |
| fpm | 1.17.0+ | `gem install fpm` |
| rpmbuild | — | `sudo apt install rpm` (Ubuntu/Debian) or `sudo dnf install rpm-build` (Fedora/RHEL) |
| curl | — | Included in most distros |
| Internet access | — | `build-linux.sh` downloads FFmpeg 8.1 LGPL shared `.so` files on every run |

---

## Building the installers

### Windows — one command

Run from a PowerShell prompt inside `desktop/`:

```powershell
.\scripts\build-windows.ps1
```

The script:
1. Downloads FFmpeg 8.1 LGPL shared DLLs into `Desktop/ffmpeg/` (skip if already present).
2. Runs `dotnet publish -c Release -r win-x64 --self-contained -o publish-win`.
3. Verifies self-containment (`coreclr.dll`, `ffmpeg/avcodec-62.dll`, `appsettings.json` all present).
4. Compiles the Inno Setup script → `dist/Lanehop-Setup-x64.exe`.
5. Prints the path, size, and SHA-256 of the produced `.exe`.

### Linux — one command

Run from a Bash prompt inside `desktop/` on a native Linux x64 host:

```bash
bash scripts/build-linux.sh
```

The script:
1. Downloads FFmpeg 8.1 LGPL shared `.so` files into `Desktop/ffmpeg/`, replacing any already there.
2. Runs `dotnet publish -c Release -r linux-x64 --self-contained -o publish-linux`.
3. Applies defensive guards: `chmod +x publish-linux/Lanehop` (A2); flattens
   `runtimes/linux-x64/native/*.so*` into the publish root (A3 — Skia/HarfBuzz).
4. Verifies `ffmpeg/libavcodec.so*` is present in the publish output.
5. Publishes the screen helper as one trimmed file → `publish-linux-helper/ScreenHelper`.
6. Stages the file trees under `staging/usr/...` and `staging-helper/usr/...`.
7. Packages with `fpm -s dir -t deb` → `dist/lanehop_1.0.0_amd64.deb`
8. Packages with `fpm -s dir -t rpm` → `dist/lanehop-1.0.0-1.x86_64.rpm`
9. Packages the helper → `dist/lanehop-helper_1.0.0_amd64.deb` and
   `dist/lanehop-helper-1.0.0-1.x86_64.rpm`
10. Archives with `tar` → `dist/lanehop-linux-x64.tar.gz`

### Either installer with Docker (any host)

Needs only Docker, including on Apple Silicon Macs. Run from `desktop/`; the artifacts land in `dist/`:

```bash
docker build -f installer/windows/Dockerfile --output type=local,dest=dist .
docker build -f installer/linux/Dockerfile --output type=local,dest=dist .
```

The Windows build compiles `installer.iss` with Inno Setup 6 running under Wine.

---

## Artifact SHA-256 hashes

Verify the hash of each downloaded artifact **before installing** it, especially on
shared or untrusted machines. This is the only integrity check for these unsigned,
admin-elevated installers (threat model T-39-11) — it catches a corrupted/truncated
transfer or tampering before you run the package.

> **These hashes are per-build — they change every time you re-publish.** The values
> below are a snapshot of one specific build; the *durable* part is the verify command
> (below). After any rebuild, regenerate the hashes (`sha256sum dist/*` /
> `Get-FileHash`) and publish the new values alongside that release.

### v1.0.0 — build 2026-12-25

| Artifact | SHA-256 |
|---|---|
| `dist/Lanehop-Setup-x64.exe` | not rebuilt since the rename |
| `dist/lanehop_1.0.0_amd64.deb` | `3a9b531602217008ed9d388e0d27f0c454af2bc2105a7d6b96abc1fbf47616f7` |
| `dist/lanehop-1.0.0-1.x86_64.rpm` | `3d89aa7b0db953322ce9d03c8ab55b313cdbb9be5f1f5514804c5e345593d1a6` |
| `dist/lanehop-helper_1.0.0_amd64.deb` | `87373ff4cda9018a383f79a2212bfcd75a97f0db28a29693d79e146f87f8f9be` |
| `dist/lanehop-helper-1.0.0-1.x86_64.rpm` | `5c3e4b71df47c5629f12d6361634965725848e9c744285ce3d1a31ae7c7efec8` |
| `dist/lanehop-linux-x64.tar.gz` | `521d9d3199a00ca2d015b216a9d063a9ecf846f444069084cd7d1a19551242da` |

The `.deb`/`.rpm`/`.tar.gz` were built on a native Linux x64 host (Debian trixie) with
.NET 10 SDK + `fpm` + `rpm`; each is ~212 MB (self-contained .NET runtime + FFmpeg `.so`
+ Avalonia native libs). The publish landed Skia/HarfBuzz flat in the app root (no
flatten needed) and produced a valid ELF apphost.

### Verifying on Windows

```powershell
Get-FileHash .\dist\Lanehop-Setup-x64.exe -Algorithm SHA256
```

### Verifying on Linux / macOS

```bash
sha256sum dist/lanehop_1.0.0_amd64.deb
sha256sum dist/lanehop-1.0.0-1.x86_64.rpm
sha256sum dist/lanehop-linux-x64.tar.gz
```

---

## Installing each artifact

### Windows — `Lanehop-Setup-x64.exe`

1. **Verify the SHA-256** (see table above) before proceeding.
2. Double-click `Lanehop-Setup-x64.exe`.
3. **SmartScreen warning:** Because the installer is unsigned, Windows may display
   "Windows protected your PC."
   - Click **"More info"**.
   - Click **"Run anyway"**.
   - This is expected for coursework/unsigned builds. The SHA-256 hash above lets you
     verify the file was not tampered with.
4. Approve the UAC elevation prompt.
5. Follow the Inno Setup wizard (default install directory: `C:\Program Files\Lanehop`).
6. A **"Lanehop"** shortcut appears in the Start Menu and optionally launches
   the app at the end of the wizard.

**Uninstall:** Settings → Apps → "Lanehop" → Uninstall, or use the
Start Menu group "Lanehop → Uninstall Lanehop".

---

### Debian / Ubuntu — `.deb`

```bash
sudo apt install ./lanehop_1.0.0_amd64.deb
```

This installs:
- App binary and bundled runtime: `/usr/lib/lanehop/`
- Command-line wrapper: `/usr/bin/lanehop`
- Desktop launcher: `/usr/share/applications/lanehop.desktop`
- Icon set: `/usr/share/icons/hicolor/*/apps/lanehop.png`

Launch from the application menu ("Lanehop") or from a terminal:

```bash
lanehop
```

**Uninstall:**

```bash
sudo apt remove lanehop
```

---

### Fedora / RHEL / openSUSE — `.rpm`

```bash
sudo dnf install ./lanehop-1.0.0-1.x86_64.rpm     # Fedora, RHEL
sudo zypper install --allow-unsigned-rpm ./lanehop-1.0.0-1.x86_64.rpm   # openSUSE
```

Or with `rpm` directly:

```bash
sudo rpm -i lanehop-1.0.0-1.x86_64.rpm
```

Launch from the application menu or from a terminal:

```bash
lanehop
```

**Uninstall:**

```bash
sudo dnf remove lanehop
# or
sudo rpm -e lanehop
```

---

### Wayland desktops — `lanehop-helper`

On a Wayland desktop the app cannot read the screen or use mouse and keyboard by itself. The optional
`lanehop-helper` package adds a small system service that does, without asking anybody at the device. X11
desktops do not need it. Without it, the app uses the desktop's own screen sharing, see
[below](#wayland-desktops-without-lanehop-helper). Install it next to the app, of the same version:

```bash
sudo apt install ./lanehop_1.0.0_amd64.deb ./lanehop-helper_1.0.0_amd64.deb
sudo dnf install ./lanehop-1.0.0-1.x86_64.rpm ./lanehop-helper-1.0.0-1.x86_64.rpm
sudo zypper install --allow-unsigned-rpm ./lanehop-1.0.0-1.x86_64.rpm ./lanehop-helper-1.0.0-1.x86_64.rpm
```

The service starts at once and at every boot. A running app finds it within 5 seconds.

This installs:
- The service program: `/usr/libexec/lanehop-helper`
- Its systemd unit: `/usr/lib/systemd/system/lanehop-helper.service`
- While it runs, a local socket: `/run/lanehop-helper/helper.sock`
- While the app is connected, two virtual devices, "Lanehop keyboard" and "Lanehop pointer". They
  appear in the desktop's keyboard and mouse settings, and the device's keyboard layout applies to them.

What to know:
- The service runs as root, has no network access, and answers only the app installed at
  `/usr/lib/lanehop/Lanehop`, run by the user who is in front of the screen. The app from the
  `.tar.gz` is refused. The real protection is the user account: a harmful program that already runs as the
  user in front can get into the app and use the helper through it.
- After an update of the app, restart it: the running old version is refused.
- After an update of the helper alone, or of the app alone, control and picture stop: both must have the
  same version.
- It accepts a fixed list of keys, three mouse buttons, the wheel and pointer positions, and logs none of
  them. Alt+PrintScreen and Ctrl+Alt+F1 to F12 are refused, because they control the system itself.
- Text from a phone's keyboard or the "Type text" box is typed by the desktop itself, in any language and on
  any keyboard layout, see [below](#typed-text-on-wayland-desktops).
- Clipboard sync does not need `lanehop-helper`: the app asks the desktop directly. It works on KDE Plasma and
  other desktops that let clipboard managers in. GNOME on Wayland does not, so there the clipboard is shown as
  not supported in this session; GNOME on Xorg works.
- With several monitors, the first active one is shown, and the mouse works on that one.
- A rotated monitor is shown unrotated, and clicks land in the wrong place.
- Control needs the kernel's `uinput` module, which the service loads. Without it the picture works, and
  the log says `no virtual keyboard and mouse`.

Check and troubleshoot:

```bash
systemctl status lanehop-helper
journalctl -u lanehop-helper
```

**Uninstall** (stops the service and removes everything it added, the virtual devices too):

```bash
sudo apt remove lanehop-helper      # or: dnf remove, zypper remove
```

---

### Wayland desktops without `lanehop-helper`

When `lanehop-helper` is missing or stopped, or cannot read the graphics card, the app uses the screen sharing of
the desktop environment. Somebody at the device has to allow it once:

- The desktop asks when the first viewer connects, or after a click on **Allow screen sharing** in the app.
  Allow remote control too, and leave the box ticked that keeps the permission. On GNOME, **Allow Remote
  Interaction** is off at first: switch it on, or the viewer can only watch.
- The desktop cannot ask while the device is locked. The question appears after unlocking.
- GNOME ends sharing whenever the screen locks. Lanehop keeps the permission, and a viewer sees the desktop again
  after somebody has unlocked the device. `lanehop-helper` does not depend on this.
- After that no question appears, also not after a restart of the app. The permission is kept in
  `~/.local/share/lanehop/sharing.json`, which only its owner can read.
- After a refusal, or when sharing is ended from the desktop's own sharing sign, the desktop asks again only
  after a click on the button or a restart of the app.
- Sharing is open only while a viewer is connected, and ends a few seconds after the last one leaves.
- Once `lanehop-helper` works, the app switches to it, also in the middle of a connection.

It needs `xdg-desktop-portal` with a backend that offers remote control, and the PipeWire library
(`libpipewire-0.3`), which the packages recommend but do not require. KDE Plasma and GNOME have both. If either is missing,
the app reports that `lanehop-helper` is needed, or, when the helper runs but cannot read the graphics card, that
the picture can't be read on this graphics card. The login screen can only be shown with `lanehop-helper`. The app
from the `.tar.gz` can use sharing as well.

---

### Which Wayland desktops and graphics cards work

| | `lanehop-helper` | Desktop's own sharing |
|---|---|---|
| KDE Plasma 6.8, AMD graphics | works | works |
| GNOME 48, virtual machine, also scaled to 200 % | works; in Parallels the mouse cursor is upside down | works |
| Intel graphics | not tested | not tested |
| NVIDIA graphics | not tested; the open `nouveau` driver probably does not work | not tested |

The cursor in Parallels comes from its virtual graphics card and has no effect on where clicks land.

---

### Typed text on Wayland desktops

Text from a phone's keyboard or the "Type text" box arrives in any language, whatever the active keyboard layout
is, with `lanehop-helper` and without it. How depends on the desktop:

- **KDE Plasma 6.5 and later:** the desktop types the text. Earlier versions answer with an error.
- **GNOME:** the text goes through IBus, the input method service that GNOME starts by itself. It needs IBus 1.5.27
  or later. For the moment of typing the app is the active input method; afterwards the user's own one is active
  again.
- **Other Wayland desktops:** not tested. Without IBus the command answers with an error.

What to know on GNOME:
- A text field has to be in focus. If there is none, nothing is typed. If it loses the focus in the middle of a
  text, for example after an Enter, the rest is not typed. The command answers with an error in both cases.
- Tested on GNOME 48 with GTK 3 and GTK 4 applications, GNOME Terminal and Firefox, also as X11 applications.
  Qt and Electron applications were not tested.
- X11 applications that use the old X input method can lose single letters: `xterm` drops "Ґ" and "ґ". GTK 4
  applications that run as X11 applications ignore Enter and Tab inside a typed text. The app cannot notice either.
- If the app is killed in the middle of a text, the keyboard goes on working, but an input method such as Pinyin
  has to be chosen again.

---

### Tarball fallback — `.tar.gz` (any Linux x64)

Use this if the `.deb`/`.rpm` is not appropriate for your distribution.

```bash
tar -xzf lanehop-linux-x64.tar.gz
./Lanehop
```

No install step. The archive is the self-contained publish directory. The binary
requires standard X11/font libraries (`libX11`, `libXrandr`, `libICE`, `libSM`, `fontconfig`) but
no .NET runtime and no system FFmpeg.

---

## INST-06 smoke-test checklist

Perform these steps on a **clean VM** — one with **no .NET runtime** and **no system
FFmpeg** installed — to verify the self-containment assertion (INST-06).

The bundled backend is: `https://port3003.kokhan.me` (API) and
`wss://port3003.kokhan.me/cable` (WebSocket). Use a test account on that server.

### Per-artifact steps

Each of the four artifacts follows the same five-step flow after installation:

| Step | Action | Pass condition |
|---|---|---|
| 1 | Install the artifact (per instructions above) | Installer completes without error |
| 2 | Launch the app (Start Menu shortcut / `.desktop` entry / terminal command / `./Lanehop`) | Login screen renders — proves .NET runtime and FFmpeg are bundled and `appsettings.json` was loaded |
| 3 | Log in with a test account | Home / device list screen appears |
| 4 | Confirm device registration | The device appears in the device list in the web UI at `https://port3003.kokhan.me` |
| 5 | Start a screen stream from the web UI | At least one video frame renders in the browser (proves WebRTC / FFmpeg pipeline works end-to-end) |

### Windows-specific additional steps

After step 5:

- Open **Settings → Apps**, find "Lanehop", click **Uninstall**.
- Confirm the Start Menu shortcut is removed and the `C:\Program Files\Lanehop`
  directory is deleted (clean uninstall verification).

### Linux .deb / .rpm additional notes

- Verify the `.desktop` entry appears in the application menu **before** manually launching.
- If step 2 fails with a missing shared-library error (`error while loading shared libraries`),
  the fpm `--depends` list may be incomplete — note the missing library name and route back
  to Plan 04 (`build-linux.sh`, fpm `--depends` list) for a fix-and-rebuild.

### Linux .tar.gz additional notes

- No `.desktop` entry is installed — launch via `./Lanehop` from the extracted
  directory only.
- A missing-library error here indicates a system dep that is absent from the clean VM.
  Note it for the `.deb`/`.rpm` `--depends` list.

---

## Pass/fail results table

Fill in the table below after running the smoke tests on clean VMs.

> **Note:** The three Linux artifacts require `build-linux.sh` to be run first on a
> native Linux x64 host (see [Linux build prerequisites](#linux-produces-deb-rpm-targz)).
> Their rows are marked BUILD DEFERRED until that run is completed.

| Artifact | Clean VM OS | Build status | Install | Launch / Login screen | Device registers | Screen stream | Overall |
|---|---|---|---|---|---|---|---|
| `Lanehop-Setup-x64.exe` | Windows 10/11 (no .NET, no FFmpeg) | NOT BUILT | [ ] | [ ] | [ ] | [ ] | PENDING |
| `lanehop_1.0.0_amd64.deb` | Debian 12 / Ubuntu 24.04 (no .NET, no FFmpeg) | BUILT | [ ] | [ ] | [ ] | [ ] | PENDING |
| `lanehop-1.0.0-1.x86_64.rpm` | Fedora 40 / RHEL 9 (no .NET, no FFmpeg) | BUILT | [ ] | [ ] | [ ] | [ ] | PENDING |
| `lanehop-linux-x64.tar.gz` | Any Linux x64 (no .NET, no FFmpeg) | BUILT | [ ] | [ ] | [ ] | [ ] | PENDING |

Mark each cell with **PASS**, **FAIL (description)**, or **SKIP (reason)**.

### On failure

- **No login UI (blank window or crash at startup):** `appsettings.json` not loaded or
  FFmpeg not found. Check that `AppContext.BaseDirectory` points to the install dir
  (non-single-file publish). Verify `appsettings.json` and `ffmpeg/` are present inside
  the install dir. Rebuild via `build-windows.ps1` / `build-linux.sh` (which verify both).
- **Missing X11/font library on Linux (deb/rpm):** Note the library name and add it to
  fpm `--depends` in `scripts/build-linux.sh`, then rebuild. Route back to Plan 04.
- **Device does not register:** Confirm `port3003.kokhan.me` is reachable from the VM.
  The bundled `appsettings.json` contains the prod URLs; no configuration change is needed.
- **No video frame on stream start:** FFmpeg init may have failed. Check the app logs.
  The installed `ffmpeg/` dir must contain all seven libs
  (`avcodec`, `avdevice`, `avfilter`, `avformat`, `avutil`, `swresample`, `swscale`).

---

## Troubleshooting

### SmartScreen blocks the Windows installer

Expected behavior for an unsigned installer. Click **"More info"** then **"Run anyway"**.
Verify the SHA-256 hash before proceeding (see [Artifact SHA-256 hashes](#artifact-sha-256-hashes)).

### "Unable to find FFMPEG binaries" at startup

The app launched from outside its install directory, or the `ffmpeg/` folder is missing
from the install dir. For the Windows installer, uninstall and reinstall via
`Lanehop-Setup-x64.exe`. For the tar.gz, ensure you run `./Lanehop` from
the directory you extracted the archive into (not from a symlink).

### Linux: `error while loading shared libraries: libX11.so.6`

Install the missing system library:

```bash
# Debian/Ubuntu
sudo apt install libx11-6 libxrandr2 libice6 libsm6 libfontconfig1

# Fedora/RHEL
sudo dnf install libX11 libXrandr libICE libSM fontconfig

# openSUSE
sudo zypper install libX11-6 libXrandr2 libICE6 libSM6 libfontconfig1
```

### Linux .deb: postinstall warnings about missing `update-desktop-database`

Not an error. The postinstall script guards both `update-desktop-database` and
`gtk-update-icon-cache` with `command -v ... || true`, so they are safely skipped on
minimal/headless installs. The app still works; the `.desktop` entry may not appear in
the app menu until you log out and back in (or restart the session).

### Build fails: "The system cannot find the path specified" (Windows)

The Inno Setup ISCC.exe was not found. Verify Inno Setup 6 is installed at
`C:\Program Files (x86)\Inno Setup 6\ISCC.exe`. If installed elsewhere, update the path
in `scripts/build-windows.ps1`.

### Linux build: `rpmbuild command not found`

Install `rpm-build` on the Linux build host:

```bash
# Ubuntu/Debian
sudo apt install rpm

# Fedora/RHEL
sudo dnf install rpm-build
```
