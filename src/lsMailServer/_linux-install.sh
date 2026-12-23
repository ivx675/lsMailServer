#!/usr/bin/env bash
set -euo pipefail

SERVICE_NAME="lsmailserver"
SERVICE_USER="lsmailserver"
SERVICE_FILE="/etc/systemd/system/${SERVICE_NAME}.service"
APP_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
DATA_DIR="${APP_DIR}/Data"

if (( EUID != 0 )); then
  echo "Run this script as root: sudo bash _linux-install.sh" >&2
  exit 1
fi
if ! command -v systemctl >/dev/null 2>&1 || [[ ! -d /run/systemd/system ]]; then
  echo "A running systemd installation is required." >&2
  exit 1
fi
if [[ -e "$SERVICE_FILE" ]]; then
  echo "Service file already exists: $SERVICE_FILE. Remove it first or review it manually." >&2
  exit 1
fi

# Prefer the framework-dependent release. Support a native apphost as well.
if [[ -f "${APP_DIR}/lsMailServer.dll" ]]; then
  DOTNET="$(command -v dotnet || true)"
  if [[ -z "$DOTNET" ]] || ! "$DOTNET" --list-runtimes | grep -Eq '^Microsoft\.NETCore\.App 10\.'; then
    echo ".NET 10 Runtime is required. Install it before running this script." >&2
    exit 1
  fi
  EXEC_START="${DOTNET} ${APP_DIR}/lsMailServer.dll"
elif [[ -f "${APP_DIR}/lsMailServer" ]]; then
  chmod +x "${APP_DIR}/lsMailServer"
  EXEC_START="${APP_DIR}/lsMailServer"
else
  echo "Cannot find lsMailServer.dll or lsMailServer in ${APP_DIR}." >&2
  exit 1
fi

# systemd unit directives do not support arbitrary paths with spaces safely.
if [[ "$APP_DIR" =~ [[:space:]] ]]; then
  echo "Install in a directory without whitespace: $APP_DIR" >&2
  exit 1
fi

if ! id "$SERVICE_USER" >/dev/null 2>&1; then
  useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER"
fi

mkdir -p "$DATA_DIR"
# Leave application binaries owned by the administrator; grant write access only to Data.
chown -R "${SERVICE_USER}:${SERVICE_USER}" "$DATA_DIR"
chmod 750 "$DATA_DIR"

cat > "$SERVICE_FILE" <<EOF
[Unit]
Description=lsMailServer
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
User=${SERVICE_USER}
Group=${SERVICE_USER}
WorkingDirectory=${APP_DIR}
ExecStart=${EXEC_START}
Restart=on-failure
RestartSec=5
AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=CAP_NET_BIND_SERVICE
NoNewPrivileges=true

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now "$SERVICE_NAME"
echo "Installed ${SERVICE_NAME}. Check status: systemctl status ${SERVICE_NAME}"
echo "Data directory preserved at: ${DATA_DIR}"
