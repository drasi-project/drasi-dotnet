#!/usr/bin/env bash
# Start the local Logic Apps Standard + Drasi Order Fulfillment emulator demo
# (PostgreSQL CDC + MySQL CDC cross-database join -> FulfillOrder workflow).
#
# Modes:
#   ./scripts/run-demo.sh          # Auto-selects local `func start` if `func` is installed, else `docker compose --profile app`
#   ./scripts/run-demo.sh func     # Azurite + Postgres + MySQL in Docker + local `func start` (VS Code F5 friendly)
#   ./scripts/run-demo.sh docker   # Full Docker Compose (Azurite + Postgres + MySQL + containerized Logic Apps Standard host)
#   ./scripts/run-demo.sh reset    # Wipe Docker DB/Azurite volumes and local Drasi state/index (keeps downloaded plugins cached)

set -euo pipefail

demo_dir="$(cd "$(dirname "$0")/.." && pwd)"
repo_root="$(cd "$demo_dir/../../../../.." && pwd)"
mode="${1:-auto}"

func_bin=""
if command -v func >/dev/null 2>&1; then
  func_bin="$(command -v func)"
elif [[ -x "$HOME/.azurelogicapps/dependencies/FuncCoreTools/func" ]]; then
  func_bin="$HOME/.azurelogicapps/dependencies/FuncCoreTools/func"
fi

if [[ -d "$HOME/.azurelogicapps/dependencies/DotNetSDK" ]]; then
  export PATH="$PATH:$HOME/.azurelogicapps/dependencies/DotNetSDK"
fi

if [[ "$mode" == "auto" ]]; then
  if [[ -n "$func_bin" ]]; then
    mode="func"
  else
    mode="docker"
  fi
fi

case "$mode" in
  func)
    if [[ -z "$func_bin" ]]; then
      echo "ERROR: Azure Functions Core Tools ('func') not found on PATH or in ~/.azurelogicapps/dependencies/FuncCoreTools." >&2
      exit 1
    fi

    echo "==> Publishing Warehouse Reservation API..."
    dotnet publish "$demo_dir/services/warehouse-api/WarehouseApi.csproj" -c Release -o "$demo_dir/services/warehouse-api/bin/publish" --nologo

    echo "==> Starting Azurite, PostgreSQL (Commerce), MySQL (Warehouse), and Warehouse Reservation API..."
    docker compose -f "$demo_dir/docker-compose.yml" up -d --build --wait azurite postgres mysql warehouse-api

    echo "==> Building native drasi_ffi and Logic Apps connector..."
    cargo build --release --manifest-path "$repo_root/native/Cargo.toml"
    dotnet build "$demo_dir/DemoWorkflows.csproj" -c Release --nologo

    connector_out="$demo_dir/bin/Release/net8.0"
    bundle_cache="$HOME/.azure-functions-core-tools/Functions/ExtensionBundles/Microsoft.Azure.Functions.ExtensionBundle.Workflows"
    if [[ -d "$bundle_cache" ]]; then
      echo "==> Registering Drasi connector into local ExtensionBundle.Workflows..."
      dotnet run --project "$repo_root/hosts/azure/logic-apps/src/Drasi.Azure.LogicApps.Cli" -c Release --no-launch-profile -- \
        register-bundle --bundle-root "$bundle_cache" --connector-dir "$connector_out" --verify
    else
      echo "==> Note: ExtensionBundle.Workflows cache not yet populated; first 'func start' will download it (re-run run-demo.sh once downloaded if needed)."
    fi

    echo "==> Starting Logic Apps Standard local host on http://localhost:${LOGICAPP_PORT:-7071} ..."
    if [[ "$(uname -s)" == "Darwin" ]] && [[ -f "$(dirname "$func_bin")/in-proc8/func" ]]; then
      codesign -v "$(dirname "$func_bin")/in-proc8/func" >/dev/null 2>&1 || \
        codesign --force --sign - "$(dirname "$func_bin")/in-proc8/func" >/dev/null 2>&1 || true
    fi
    cd "$demo_dir"
    FUNCTIONS_INPROC_NET8_ENABLED=1 "$func_bin" start --port "${LOGICAPP_PORT:-7071}"
    ;;

  docker)
    echo "==> Publishing Warehouse Reservation API..."
    dotnet publish "$demo_dir/services/warehouse-api/WarehouseApi.csproj" -c Release -o "$demo_dir/services/warehouse-api/bin/publish" --nologo
    echo "==> Starting Azurite + PostgreSQL + MySQL + Warehouse API + Logic Apps Standard container on http://localhost:${LOGICAPP_PORT:-7071} ..."
    docker compose -f "$demo_dir/docker-compose.yml" --profile app up --build
    ;;

  reset)
    echo "==> Stopping containers and removing Azurite, PostgreSQL, and MySQL volumes..."
    docker compose -f "$demo_dir/docker-compose.yml" --profile app down -v
    local_drasi_dir="${TMPDIR:-/tmp}/drasi/local-order-fulfillment-demo"
    if [[ -d "$local_drasi_dir" ]]; then
      echo "==> Clearing local Drasi state/index in $local_drasi_dir (keeping cached plugins)..."
      rm -rf "$local_drasi_dir/state.redb" "$local_drasi_dir/index" "$local_drasi_dir/wal"
    fi
    echo "==> Demo state reset complete."
    ;;

  *)
    echo "Unknown mode '$mode' (expected: auto, func, docker, or reset)" >&2
    exit 1
    ;;
esac
