#!/bin/sh
# Runs before a removal and before an upgrade; only the first ends the service.
# rpm passes the number of versions that stay, dpkg passes a word.
case "$1" in
  0|remove|deconfigure)
    if command -v systemctl >/dev/null 2>&1; then
      if [ -d /run/systemd/system ]; then systemctl stop lanehop-helper.service || true; fi
      systemctl disable lanehop-helper.service || true
    fi
    ;;
esac
exit 0
