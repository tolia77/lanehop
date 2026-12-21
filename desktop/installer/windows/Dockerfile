# syntax=docker/dockerfile:1
# check=skip=FromPlatformFlagConstDisallowed
#
# Build the Windows installer (Lanehop-Setup-x64.exe) from any host that has
# Docker, including Apple Silicon Macs. No Windows machine required.
#
# Usage (from desktop/):
#   docker build -f installer/windows/Dockerfile --output type=local,dest=dist .
#
# On Windows, scripts/build-windows.ps1 does the same without Docker.

# The .NET build cross-compiles, so it runs natively on the host's architecture.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS publish

WORKDIR /work

# Fetched before copying the sources so the download stays cached between builds.
# The script reads the Windows-only TEMP variable.
COPY scripts/fetch-ffmpeg-win.ps1 scripts/
RUN TEMP=/tmp pwsh -NoProfile -File scripts/fetch-ffmpeg-win.ps1

COPY . .
RUN dotnet publish Desktop/Desktop.csproj -c Release -r win-x64 --self-contained -o publish-win \
    && for f in Lanehop.exe coreclr.dll ffmpeg/avcodec-62.dll appsettings.json; do \
           test -f "publish-win/$f" || { echo "missing from publish output: $f" >&2; exit 1; }; \
       done

# Inno Setup is a Windows program, so its compiler runs under Wine on x64.
FROM --platform=linux/amd64 debian:trixie-slim AS installer

# Inno Setup 6 is a 32-bit program, hence wine32. Its own installer needs a display
# even in silent mode, which xvfb provides.
RUN dpkg --add-architecture i386 \
    && apt-get update \
    && apt-get install -y --no-install-recommends \
        wine wine64 wine32:i386 xvfb curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*

ENV WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml="

# Same major version as scripts/build-windows.ps1. Update the version and checksum together.
ARG INNO_VERSION=6.7.4
ARG INNO_SHA256=a549929319f9120716677c685535ca4671e4b937b5fdc87e2585f32d8eb30e8c
RUN set -e; \
    curl -fsSL -o /tmp/inno.exe "https://github.com/jrsoftware/issrc/releases/download/is-$(echo "$INNO_VERSION" | tr . _)/innosetup-${INNO_VERSION}.exe"; \
    echo "$INNO_SHA256  /tmp/inno.exe" | sha256sum -c -; \
    Xvfb :9 >/dev/null 2>&1 & \
    export DISPLAY=:9; sleep 1; \
    wineboot -i; \
    wine /tmp/inno.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /ALLUSERS '/DIR=C:\inno'; \
    wineserver -k || true; \
    rm /tmp/inno.exe; \
    test -f "$HOME/.wine/drive_c/inno/ISCC.exe"

WORKDIR /work
COPY installer/windows/installer.iss installer/windows/
COPY Desktop/Assets/app.ico Desktop/Assets/
COPY --from=publish /work/publish-win publish-win
RUN wine 'C:\inno\ISCC.exe' /Q installer/windows/installer.iss \
    && test -f dist/Lanehop-Setup-x64.exe

# Export-only stage: `--output type=local,dest=dist` copies just the installer.
FROM scratch AS artifacts
COPY --from=installer /work/dist/ /
