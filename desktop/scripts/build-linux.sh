#!/usr/bin/env bash
# scripts/build-linux.sh
# One-command Linux build: fetches FFmpeg .so libs, self-contained-publishes
# linux-x64, stages the packaging trees, and produces .deb and .rpm of the app and of the
# optional screen helper, and a .tar.gz of the app.
#
# Prerequisites (Linux x64 build host):
#   - .NET 10 SDK  (https://dotnet.microsoft.com/download)
#   - gem install fpm  (https://fpm.readthedocs.io)
#   - rpm-build (sudo apt-get install rpm  OR  sudo dnf install rpm-build)
#   - curl, tar, realpath (standard on Debian/Ubuntu/Fedora)
#
# Usage: bash scripts/build-linux.sh
# Run from any directory; all paths are resolved relative to this script's location.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
CSPROJ="$REPO_ROOT/Desktop/Desktop.csproj"
HELPER_CSPROJ="$REPO_ROOT/ScreenHelper/ScreenHelper.csproj"
PUBLISH_DIR="$REPO_ROOT/publish-linux"
HELPER_PUBLISH_DIR="$REPO_ROOT/publish-linux-helper"
STAGING_DIR="$REPO_ROOT/staging"
HELPER_STAGING_DIR="$REPO_ROOT/staging-helper"
DIST_DIR="$REPO_ROOT/dist"
INSTALLER_LINUX="$REPO_ROOT/installer/linux"
ASSETS_DIR="$REPO_ROOT/Desktop/Assets"

VERSION="1.0.0"

echo "=== Linux build ==="
echo "  Repo:    $REPO_ROOT"
echo "  Version: $VERSION"

# --- Step 1: Fetch FFmpeg .so libs ---
# No config swapping needed: appsettings.json ships production values and
# appsettings.Development.json is copied on Debug builds only, so the Release
# publish below picks up prod without touching the working copy.
echo ""
echo "=== Fetching FFmpeg .so libs ==="
bash "$SCRIPT_DIR/fetch-ffmpeg-linux.sh"

# --- Step 2: dotnet publish (self-contained linux-x64) ---
echo ""
echo "=== Publishing Desktop (linux-x64, self-contained) ==="
dotnet publish "$CSPROJ" \
  -c Release \
  -r linux-x64 \
  --self-contained \
  -o "$PUBLISH_DIR"

# Defensive A2 fix: ensure the ELF apphost is executable regardless of whether
# dotnet publish set the bit correctly (A2 unverified on this build host).
chmod +x "$PUBLISH_DIR/Lanehop"
echo "  chmod +x publish-linux/Lanehop (defensive A2 guard)"

echo ""
echo "=== Publishing ScreenHelper (linux-x64, one trimmed file) ==="
dotnet publish "$HELPER_CSPROJ" \
  -c Release \
  -r linux-x64 \
  --self-contained \
  -o "$HELPER_PUBLISH_DIR"

# --- Step 2b: Defensive A3 fix — flatten runtimes/linux-x64/native/*.so* into the publish root ---
# A3 (libSkiaSharp.so / libHarfBuzzSharp.so location) was NOT verified on a clean Linux build.
# If dotnet publish leaves them under runtimes/linux-x64/native/ instead of the app root,
# the app will fail to load Skia at runtime. Unconditionally flatten: this is a no-op if the
# files are already flat, and a fix if they are not.
if compgen -G "$PUBLISH_DIR/runtimes/linux-x64/native/*.so*" >/dev/null 2>/dev/null; then
  echo "  Flattening runtimes/linux-x64/native/*.so* into publish root (defensive A3 guard)"
  cp -an "$PUBLISH_DIR/runtimes/linux-x64/native/"*.so* "$PUBLISH_DIR/" 2>/dev/null || true
else
  echo "  runtimes/linux-x64/native/ absent or empty -- skipping A3 flatten (already flat)"
fi

# --- Step 3: Verify FFmpeg .so presence in publish output ---
echo ""
echo "=== Verifying FFmpeg .so in publish output ==="
if ! compgen -G "$PUBLISH_DIR/ffmpeg/libavcodec.so.62" >/dev/null 2>/dev/null; then
  echo "ERROR: publish-linux/ffmpeg/libavcodec.so* not found." >&2
  echo "       Ensure the csproj linux-x64 ItemGroup (ffmpeg/**/*.so*) is present" >&2
  echo "       and that fetch-ffmpeg-linux.sh populated Desktop/ffmpeg/ correctly." >&2
  exit 1
fi
echo "  publish-linux/ffmpeg/libavcodec.so* -- OK"

# --- Step 4: Stage packaging tree ---
echo ""
echo "=== Staging packaging tree ==="
rm -rf "$STAGING_DIR"

# 4a: App binaries -> /usr/lib/lanehop/
LIB_DEST="$STAGING_DIR/usr/lib/lanehop"
mkdir -p "$LIB_DEST"
cp -a "$PUBLISH_DIR"/. "$LIB_DEST"/

# 4b: Wrapper -> /usr/bin/lanehop (0755)
BIN_DEST="$STAGING_DIR/usr/bin"
mkdir -p "$BIN_DEST"
cp "$INSTALLER_LINUX/launcher" "$BIN_DEST/lanehop"
chmod 755 "$BIN_DEST/lanehop"

# 4c: .desktop entry -> /usr/share/applications/
APPS_DEST="$STAGING_DIR/usr/share/applications"
mkdir -p "$APPS_DEST"
cp "$INSTALLER_LINUX/app.desktop" "$APPS_DEST/lanehop.desktop"

# 4d: Icon PNG set -> /usr/share/icons/hicolor/<size>x<size>/apps/
for size in 16 32 48 64 128 256 512; do
  ICON_SRC="$ASSETS_DIR/app-${size}.png"
  ICON_DEST="$STAGING_DIR/usr/share/icons/hicolor/${size}x${size}/apps"
  mkdir -p "$ICON_DEST"
  if [ -f "$ICON_SRC" ]; then
    cp "$ICON_SRC" "$ICON_DEST/lanehop.png"
  else
    echo "  WARNING: $ICON_SRC not found -- skipping ${size}x${size} icon"
  fi
done

# 4e: Screen helper -> its own tree
rm -rf "$HELPER_STAGING_DIR"
install -D -m 755 "$HELPER_PUBLISH_DIR/ScreenHelper" "$HELPER_STAGING_DIR/usr/libexec/lanehop-helper"
install -D -m 644 "$INSTALLER_LINUX/helper/helper.service" \
  "$HELPER_STAGING_DIR/usr/lib/systemd/system/lanehop-helper.service"

echo "  Staging trees:"
find "$STAGING_DIR/usr" "$HELPER_STAGING_DIR/usr" -maxdepth 3 -type d | sort | sed 's|^|    |'

# --- Step 5: Create output directory ---
mkdir -p "$DIST_DIR"

# --- Step 6: fpm .deb ---
# PipeWire is only recommended: the app loads it when it has to use the desktop's own screen sharing.
echo ""
echo "=== Building .deb ==="
fpm -s dir -t deb \
  --name lanehop \
  --version "$VERSION" \
  --architecture amd64 \
  --description "Self-contained remote desktop client" \
  --maintainer "Lanehop" \
  --url "https://port3003.kokhan.me" \
  --depends "libx11-6" \
  --depends "libxrandr2" \
  --depends "libice6" \
  --depends "libsm6" \
  --depends "libfontconfig1" \
  --deb-recommends "libpipewire-0.3-0t64 | libpipewire-0.3-0" \
  --after-install "$INSTALLER_LINUX/postinstall.sh" \
  --package "$DIST_DIR/" \
  -C "$STAGING_DIR" \
  usr

# --- Step 7: fpm .rpm ---
echo ""
echo "=== Building .rpm ==="
# Note: requires rpm-build on the build host (apt install rpm OR dnf install rpm-build)
# Dependencies name the library files, because package names differ between Fedora and openSUSE.
fpm -s dir -t rpm \
  --name lanehop \
  --version "$VERSION" \
  --architecture x86_64 \
  --description "Self-contained remote desktop client" \
  --maintainer "Lanehop" \
  --url "https://port3003.kokhan.me" \
  --depends "libX11.so.6()(64bit)" \
  --depends "libXrandr.so.2()(64bit)" \
  --depends "libICE.so.6()(64bit)" \
  --depends "libSM.so.6()(64bit)" \
  --depends "libfontconfig.so.1()(64bit)" \
  --rpm-tag "Recommends: libpipewire-0.3.so.0()(64bit)" \
  --after-install "$INSTALLER_LINUX/postinstall.sh" \
  --package "$DIST_DIR/" \
  -C "$STAGING_DIR" \
  usr

# --- Step 7b: fpm screen helper ---
# libdrm and libsystemd are for the helper itself; EGL, OpenGL ES and GBM are what the app needs to
# turn its buffers into a picture. Both packages speak the same protocol version, so they go together.
echo ""
echo "=== Building the screen helper packages ==="
HELPER_FPM=(
  -s dir
  --name lanehop-helper
  --version "$VERSION"
  --description "Lets Lanehop show Wayland desktops"
  --maintainer "Lanehop"
  --url "https://port3003.kokhan.me"
  --after-install "$INSTALLER_LINUX/helper/after-install.sh"
  --before-remove "$INSTALLER_LINUX/helper/before-remove.sh"
  --after-remove "$INSTALLER_LINUX/helper/after-remove.sh"
  --package "$DIST_DIR/"
  -C "$HELPER_STAGING_DIR"
)
fpm "${HELPER_FPM[@]}" -t deb \
  --architecture amd64 \
  --depends "lanehop (= $VERSION)" \
  --depends "systemd" \
  --depends "libsystemd0" \
  --depends "libdrm2" \
  --depends "libegl1" \
  --depends "libgles2" \
  --depends "libgbm1" \
  usr
fpm "${HELPER_FPM[@]}" -t rpm \
  --architecture x86_64 \
  --depends "lanehop = $VERSION" \
  --depends "systemd" \
  --depends "libsystemd.so.0()(64bit)" \
  --depends "libdrm.so.2()(64bit)" \
  --depends "libEGL.so.1()(64bit)" \
  --depends "libGLESv2.so.2()(64bit)" \
  --depends "libgbm.so.1()(64bit)" \
  usr

# --- Step 8: tar.gz fallback ---
echo ""
echo "=== Building .tar.gz fallback ==="
tar -czf "$DIST_DIR/lanehop-linux-x64.tar.gz" -C "$PUBLISH_DIR" .

# --- Done ---
echo ""
echo "=== Build complete ==="
echo "  Artifacts:"
ls -lh "$DIST_DIR/"*.deb "$DIST_DIR/"*.rpm "$DIST_DIR/"*.tar.gz 2>/dev/null | sed 's|^|    |'
echo ""
echo "  Expected filenames:"
echo "    dist/lanehop_${VERSION}_amd64.deb"
echo "    dist/lanehop-${VERSION}-1.x86_64.rpm"
echo "    dist/lanehop-helper_${VERSION}_amd64.deb"
echo "    dist/lanehop-helper-${VERSION}-1.x86_64.rpm"
echo "    dist/lanehop-linux-x64.tar.gz"
