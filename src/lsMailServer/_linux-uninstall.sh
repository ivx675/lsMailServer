#!/usr/bin/env bash
set -euo pipefail

SERVICE_NAME="lsmailserver"
SERVICE_FILE="/etc/systemd/system/${SERVICE_NAME}.service"

if (( EUID != 0 )); then
  echo "Run this script as root: sudo bash _linux-uninstall.sh" >&2
  exit 1
fi
if ! command -v systemctl >/dev/null 2>&1 || [[ ! -d /run/systemd/system ]]; then
  echo "A running systemd installation is required." >&2
  exit 1
fi
if [[ ! -f "$SERVICE_FILE" ]]; then
  echo "Service file not found: $SERVICE_FILE. Nothing to remove."
  exit 0
fi

systemctl stop "$SERVICE_NAME" || true
systemctl disable "$SERVICE_NAME" || true
rm -- "$SERVICE_FILE"
systemctl daemon-reload
systemctl reset-failed "$SERVICE_NAME" >/dev/null 2>&1 || true

echo "Removed ${SERVICE_NAME} systemd service."
echo "Application files, Data directory, and service account were preserved."
