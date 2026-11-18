#!/usr/bin/env bash
# Heimdall Industrial Edge Agent - Linux Service Installer
set -euo pipefail

if [[ $EUID -ne 0 ]]; then
   echo "Error: This installation script must be run as root (or with sudo)." >&2
   exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BINARY_SOURCE="${1:-${SCRIPT_DIR}/heimdall-agent}"
INSTALL_BIN="/usr/local/bin/heimdall-agent"
SERVICE_NAME="heimdall-agent"
SERVICE_FILE="/etc/systemd/system/${SERVICE_NAME}.service"
CONFIG_DIR="/etc/heimdall"                 # agent.env: root-owned, read by systemd
DATA_DIR="/var/lib/heimdall-agent"
AGENT_CONFIG_DIR="$DATA_DIR/config"        # agent.json: owned by the service, which rewrites it at runtime
AGENT_USER="heimdall-agent"
PLUGIN_USER="heimdall-plugin"

echo "=== Installing Heimdall Industrial Edge Agent Service ==="

# 1. Check for compiled binary
if [[ ! -f "$BINARY_SOURCE" ]]; then
    echo "Error: Binary not found at '$BINARY_SOURCE'." >&2
    echo "Usage: sudo ./install-service.sh [path_to_heimdall_agent_binary]" >&2
    exit 1
fi

# 2. Create system user and group if missing
if ! id -u "$AGENT_USER" >/dev/null 2>&1; then
    echo "Creating system user '$AGENT_USER'..."
    useradd -r -s /bin/false -d "$DATA_DIR" -M -c "Heimdall Agent Service" "$AGENT_USER"
fi
# Confined process plugins run as this unprivileged account (User= of their transient unit), never as root. Only an
# agent running as root can start them; this unit runs the agent as '$AGENT_USER', so confined plugins are refused
# here (with the reason in their status) unless agent.json sets AllowUnconfinedPlugins. Grant the account the paths a
# plugin's fs.read / fs.write scopes name.
if ! id -u "$PLUGIN_USER" >/dev/null 2>&1; then
    echo "Creating system user '$PLUGIN_USER' (confined plugins)..."
    useradd -r -s /usr/sbin/nologin -d /nonexistent -M -U -c "Heimdall agent plugins" "$PLUGIN_USER"
fi

# 3. Create required runtime directories
echo "Creating runtime directories..."
mkdir -p "$CONFIG_DIR"
mkdir -p "$DATA_DIR/spool" "$AGENT_CONFIG_DIR"

# No log directory: the agent logs to stdout, which systemd keeps in the journal (journalctl -u heimdall-agent).
chown -R "$AGENT_USER:$AGENT_USER" "$DATA_DIR"
chmod 750 "$DATA_DIR"
chmod 700 "$AGENT_CONFIG_DIR"

# 4. Install binary
echo "Installing binary to $INSTALL_BIN..."
cp -f "$BINARY_SOURCE" "$INSTALL_BIN"
chmod 755 "$INSTALL_BIN"

# 5. Install environment config template if not present
if [[ ! -f "$CONFIG_DIR/agent.env" ]]; then
    if [[ -f "$SCRIPT_DIR/agent.env.example" ]]; then
        echo "Installing default environment configuration to $CONFIG_DIR/agent.env..."
        cp "$SCRIPT_DIR/agent.env.example" "$CONFIG_DIR/agent.env"
        chmod 600 "$CONFIG_DIR/agent.env"
    fi
fi

# 6. JSON configuration. The agent rewrites it at runtime, so it lives in its own data directory, owned
#    by the service user and readable by nobody else (it holds credentials). Earlier versions installed it
#    to $CONFIG_DIR, where the service could not write it: move that file over once.
if [[ ! -f "$AGENT_CONFIG_DIR/agent.json" ]]; then
    if [[ -f "$CONFIG_DIR/agent.json" ]]; then
        echo "Moving the JSON configuration $CONFIG_DIR/agent.json to $AGENT_CONFIG_DIR/agent.json..."
        install -o "$AGENT_USER" -g "$AGENT_USER" -m 600 "$CONFIG_DIR/agent.json" "$AGENT_CONFIG_DIR/agent.json"
        mv -f "$CONFIG_DIR/agent.json" "$CONFIG_DIR/agent.json.migrated"
        chmod 600 "$CONFIG_DIR/agent.json.migrated"   # it holds the same credentials
    elif [[ -f "$SCRIPT_DIR/default-config.json" ]]; then
        echo "Installing default JSON configuration to $AGENT_CONFIG_DIR/agent.json..."
        install -o "$AGENT_USER" -g "$AGENT_USER" -m 600 "$SCRIPT_DIR/default-config.json" "$AGENT_CONFIG_DIR/agent.json"
    fi
fi

# 7. Install systemd service unit
echo "Installing systemd service unit..."
cp -f "$SCRIPT_DIR/heimdall-agent.service" "$SERVICE_FILE"
chmod 644 "$SERVICE_FILE"

# 8. Reload systemd daemon and start service
echo "Reloading systemd daemon..."
systemctl daemon-reload
echo "Enabling and starting $SERVICE_NAME..."
systemctl enable "$SERVICE_NAME"
systemctl restart "$SERVICE_NAME"

echo "=== Heimdall Agent Service Installed and Started Successfully ==="
echo "Environment: $CONFIG_DIR/agent.env (sudoedit); settings: $AGENT_CONFIG_DIR/agent.json (sudoedit)."
systemctl status "$SERVICE_NAME" --no-pager || true
