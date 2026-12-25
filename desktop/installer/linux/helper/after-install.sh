#!/bin/sh
# Starts the service after an install and restarts it after an upgrade.
# A problem with systemd must not leave the package half installed.
if command -v systemctl >/dev/null 2>&1; then
  if [ -d /run/systemd/system ]; then systemctl daemon-reload || true; fi
  systemctl enable lanehop-helper.service || true
  if [ -d /run/systemd/system ]; then systemctl restart lanehop-helper.service || true; fi
fi
exit 0
