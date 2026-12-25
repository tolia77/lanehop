#!/bin/sh
# Makes systemd forget the service once its file is gone.
case "$1" in
  0|remove|purge)
    if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
      systemctl daemon-reload || true
      systemctl reset-failed lanehop-helper.service 2>/dev/null || true
    fi
    rm -rf /run/lanehop-helper
    ;;
esac
exit 0
