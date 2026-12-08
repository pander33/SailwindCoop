#!/bin/sh
set -eu

SCRIPT_DIR="$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)"
cd "$SCRIPT_DIR"

if [ ! -f "$SCRIPT_DIR/server.config.json" ] && [ -f "$SCRIPT_DIR/server.config.example.json" ]; then
    cp "$SCRIPT_DIR/server.config.example.json" "$SCRIPT_DIR/server.config.json"
    echo "[SailwindCoop.Server] Created default server.config.json next to start-server.sh."
fi

BIN_PATH="$SCRIPT_DIR/SailwindCoop.Server"
DLL_PATH="$SCRIPT_DIR/SailwindCoop.Server.dll"

if [ -f "$BIN_PATH" ]; then
    if [ ! -x "$BIN_PATH" ]; then
        chmod +x "$BIN_PATH" 2>/dev/null || {
            echo "[SailwindCoop.Server] Error: '$BIN_PATH' is not executable and chmod +x failed." >&2
            exit 1
        }
    fi
    exec "$BIN_PATH" "$@"
fi

if [ -f "$DLL_PATH" ]; then
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "[SailwindCoop.Server] Error: .NET 8 runtime ('dotnet') was not found in PATH." >&2
        echo "Install the .NET 8 Runtime or use a self-contained server package." >&2
        exit 1
    fi
    exec dotnet "$DLL_PATH" "$@"
fi

has_config_or_world=0
for arg in "$@"; do
    case "$arg" in
        --config|--world) has_config_or_world=1 ;;
    esac
done

DEV_BIN="$SCRIPT_DIR/bin/Release/net8.0/SailwindCoop.Server"
DEV_DLL="$SCRIPT_DIR/bin/Release/net8.0/SailwindCoop.Server.dll"
DEV_PROJ="$SCRIPT_DIR/SailwindCoop.Server.csproj"

if [ ! -f "$DEV_BIN" ] && [ ! -f "$DEV_DLL" ] && [ -f "$DEV_PROJ" ]; then
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "[SailwindCoop.Server] Error: .NET 8 SDK/runtime ('dotnet') was not found in PATH." >&2
        exit 1
    fi
    echo "[SailwindCoop.Server] Building Server project..."
    dotnet build "$DEV_PROJ" -c Release --nologo
fi

if [ -f "$DEV_BIN" ]; then
    chmod +x "$DEV_BIN" 2>/dev/null || true
    if [ "$has_config_or_world" -eq 1 ]; then
        exec "$DEV_BIN" "$@"
    fi
    exec "$DEV_BIN" --config "$SCRIPT_DIR/server.config.json" "$@"
fi

if [ -f "$DEV_DLL" ]; then
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "[SailwindCoop.Server] Error: .NET 8 runtime ('dotnet') was not found in PATH." >&2
        exit 1
    fi
    if [ "$has_config_or_world" -eq 1 ]; then
        exec dotnet "$DEV_DLL" "$@"
    fi
    exec dotnet "$DEV_DLL" --config "$SCRIPT_DIR/server.config.json" "$@"
fi

echo "[SailwindCoop.Server] Error: Neither '$BIN_PATH' nor '$DLL_PATH' was found." >&2
exit 1
