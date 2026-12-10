#!/usr/bin/env bash
# End-to-end automated smoke test for the multi-stage Order Fulfillment Logic Apps + Drasi demo.
#
# Verifies every continuous-query-driven state transition AND inventory reservation:
#   1. Creating Order 1001 (outstanding_balance=45.00, status='created') starts FulfillOrder -> Running at Wait_For_Submitted.
#   2. Updating status='submitted' advances workflow -> Running at Wait_Until_Ready_To_Pick (blocked on outstanding_balance > 0).
#   3. Clearing outstanding_balance=0 triggers cross-DB join `orders-ready-to-pick` -> Pick_And_Reserve_Inventory reserves
#      2 units of SKU-100 in MySQL Warehouse.inventory (reserved=2) and sets Commerce.orders status='picked' -> Running at Wait_For_Shipped.
#   4. Updating status='shipped' advances workflow -> Running at Wait_For_Delivered.
#   5. Updating status='delivered' completes workflow -> Succeeded!
#   6. Second order (Order 1002 for 3x SKU-200 where on_hand=1) pauses at Wait_Until_Ready_To_Pick until MySQL restocks SKU-200,
#      then reserves 3 units in MySQL and progresses through shipped -> delivered -> Succeeded!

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

export COMPOSE_PROJECT_NAME="${COMPOSE_PROJECT_NAME:-drasi-logicapps-smoke}"
export LOGICAPP_PORT="${LOGICAPP_PORT:-17071}"
export AZURITE_BLOB_PORT="${AZURITE_BLOB_PORT:-20000}"
export AZURITE_QUEUE_PORT="${AZURITE_QUEUE_PORT:-20001}"
export AZURITE_TABLE_PORT="${AZURITE_TABLE_PORT:-20002}"
export POSTGRES_PORT="${POSTGRES_PORT:-15844}"
export MYSQL_PORT="${MYSQL_PORT:-13320}"
export WAREHOUSE_API_PORT="${WAREHOUSE_API_PORT:-18085}"

base_url="http://127.0.0.1:${LOGICAPP_PORT}"
master_key="${LOGICAPP_MASTER_KEY:-drasi-local-emulator-master-key}"
func_pid=""
func_log="$demo_dir/.smoke-func.log"

smoke_storage_root="${TMPDIR:-/tmp}/drasi-smoke-$$"
smoke_drasi_dir="${smoke_storage_root}/drasi-smoke-$$-order-fulfillment-demo"

cleanup() {
  if [[ -n "$func_pid" ]] && kill -0 "$func_pid" >/dev/null 2>&1; then
    kill "$func_pid" >/dev/null 2>&1 || true
    sleep 1
    kill -9 "$func_pid" >/dev/null 2>&1 || true
  fi
  rm -rf "$func_log" "$smoke_storage_root"
  for svc in warehouse-api mysql postgres logicapp; do
    docker rm -f "${COMPOSE_PROJECT_NAME}-${svc}-1" >/dev/null 2>&1 || true
  done
  if [[ "${SMOKE_STARTED_AZURITE:-0}" == "1" ]]; then
    docker rm -f "${COMPOSE_PROJECT_NAME}-azurite-1" >/dev/null 2>&1 || true
  fi
  docker network rm "${COMPOSE_PROJECT_NAME}_default" >/dev/null 2>&1 || true
}
trap cleanup EXIT

dump_host_logs() {
  if [[ "$mode" == "func" && -f "$func_log" ]]; then
    tail -n 120 "$func_log" >&2 || true
    docker compose -f "$demo_dir/docker-compose.yml" logs warehouse-api >&2 || true
  else
    docker compose -f "$demo_dir/docker-compose.yml" --profile app logs logicapp warehouse-api >&2 || true
  fi
}

query_runs_json() {
  if [[ "$mode" == "func" ]]; then
    curl -fsS "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs?api-version=2020-05-01-preview" 2>/dev/null || true
  else
    curl -fsS "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs?api-version=2020-05-01-preview&code=${master_key}" 2>/dev/null || true
  fi
}

query_run_detail_json() {
  local run_id="$1"
  local suffix="${2:-}"
  if [[ "$mode" == "func" ]]; then
    curl -fsS "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs/${run_id}${suffix}?api-version=2020-05-01-preview" 2>/dev/null || true
  else
    curl -fsS "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs/${run_id}${suffix}?api-version=2020-05-01-preview&code=${master_key}" 2>/dev/null || true
  fi
}

list_run_ids() {
  python3 -c '
import sys, json
raw = sys.stdin.read().strip()
if not raw:
    sys.exit(0)
data = json.loads(raw)
for r in data.get("value", []):
    if r.get("name"):
        print(r["name"])
' <<<"$(query_runs_json)" 2>/dev/null || true
}

find_new_run_id() {
  local known_ids="$1"
  python3 -c '
import sys, json
known = set(sys.argv[1].split())
raw = sys.stdin.read().strip()
if not raw:
    sys.exit(0)
data = json.loads(raw)
for r in data.get("value", []):
    rid = r.get("name", "")
    if rid and rid not in known:
        print(rid)
        break
' "$known_ids" <<<"$(query_runs_json)" 2>/dev/null || true
}

get_run_status() {
  local run_id="$1"
  python3 -c '
import sys, json
raw = sys.stdin.read().strip()
print(json.loads(raw).get("properties", {}).get("status", "") if raw else "")
' <<<"$(query_run_detail_json "$run_id")" 2>/dev/null || true
}

get_action_status() {
  local run_id="$1"
  local action_name="$2"
  local expanded
  if [[ "$mode" == "func" ]]; then
    expanded="$(curl -fsS "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs/${run_id}?api-version=2020-05-01-preview&%24expand=properties/actions" 2>/dev/null || true)"
  else
    expanded="$(curl -fsS "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs/${run_id}?api-version=2020-05-01-preview&%24expand=properties/actions&code=${master_key}" 2>/dev/null || true)"
  fi
  python3 -c '
import sys, json
target = sys.argv[1]
raw = sys.stdin.read().strip()
if not raw:
    sys.exit(0)
actions = json.loads(raw).get("properties", {}).get("actions", {})
print(actions.get(target, {}).get("status", ""))
' "$action_name" <<<"$expanded" 2>/dev/null || true
}

wait_for_condition() {
  local desc="$1"
  local timeout_sec="$2"
  local cmd="$3"
  for _ in $(seq 1 "$timeout_sec"); do
    if eval "$cmd"; then
      return 0
    fi
    sleep 1
  done
  echo "ERROR: Timed out waiting for: $desc" >&2
  dump_host_logs
  exit 1
}

echo "==> Publishing Warehouse Reservation API..."
dotnet publish "$demo_dir/services/warehouse-api/WarehouseApi.csproj" -c Release -o "$demo_dir/services/warehouse-api/bin/publish" --nologo

if [[ "$mode" == "func" ]]; then
  if nc -z 127.0.0.1 10000 >/dev/null 2>&1; then
    docker compose -f "$demo_dir/docker-compose.yml" up -d --build --wait postgres mysql warehouse-api
    azurite_conn="UseDevelopmentStorage=true"
  else
    export SMOKE_STARTED_AZURITE=1
    export AZURITE_BLOB_PORT=10000
    export AZURITE_QUEUE_PORT=10001
    export AZURITE_TABLE_PORT=10002
    docker compose -f "$demo_dir/docker-compose.yml" up -d --build --wait azurite postgres mysql warehouse-api
    azurite_conn="UseDevelopmentStorage=true"
  fi

  mkdir -p "$smoke_drasi_dir/plugins" "$smoke_storage_root/site"
  cached_plugins="${TMPDIR:-/tmp}/drasi/local-order-fulfillment-demo/plugins"
  if [[ -d "$cached_plugins" ]]; then
    cp -f "$cached_plugins"/* "$smoke_drasi_dir/plugins/" 2>/dev/null || true
  fi

  cp -R "$demo_dir/host.json" "$demo_dir/connections.json" "$demo_dir/drasi.yaml" "$demo_dir/FulfillOrder" "$smoke_storage_root/site/"
  cat >"$smoke_storage_root/site/local.settings.json" <<EOF
{
  "IsEncrypted": false,
  "Values": {
    "AzureWebJobsStorage": "${azurite_conn}",
    "FUNCTIONS_WORKER_RUNTIME": "dotnet",
    "FUNCTIONS_INPROC_NET8_ENABLED": "1",
    "WEBSITE_SITE_NAME": "drasi-smoke-$$",
    "WORKFLOWS_SUBSCRIPTION_ID": "00000000-0000-0000-0000-000000000000",
    "WORKFLOWS_RESOURCE_GROUP_NAME": "local-emulator",
    "WORKFLOWS_LOCATION_NAME": "westus2",
    "POSTGRES_HOST": "127.0.0.1",
    "POSTGRES_PORT": "${POSTGRES_PORT}",
    "MYSQL_HOST": "127.0.0.1",
    "MYSQL_PORT": "${MYSQL_PORT}",
    "WAREHOUSE_API_URL": "http://127.0.0.1:${WAREHOUSE_API_PORT}"
  }
}
EOF

  inproc_func="$func_bin"
  if [[ -x "$(dirname "$func_bin")/in-proc8/func" ]]; then
    inproc_func="$(dirname "$func_bin")/in-proc8/func"
  fi

  (
    cd "$smoke_storage_root/site"
    export DRASI_LOCAL_STORAGE_ROOT="${smoke_storage_root}"
    export FUNCTIONS_INPROC_NET8_ENABLED="1"
    exec "$inproc_func" host start --port "${LOGICAPP_PORT}" --no-build
  ) </dev/null >"$func_log" 2>&1 &
  func_pid=$!

  echo "==> Waiting for local Logic Apps Standard host and Drasi CDC bootstrap..."
  ready=""
  for _ in $(seq 1 90); do
    if [[ -n "$(query_runs_json)" ]] && grep -qE "Job host started|Host lock lease acquired" "$func_log" 2>/dev/null; then
      ready="true"
      break
    fi
    sleep 1
  done
else
  echo "==> Starting Azurite + PostgreSQL + MySQL + Warehouse API + Logic Apps Standard stack (mode: docker)..."
  docker compose -f "$demo_dir/docker-compose.yml" --profile app up -d --build

  echo "==> Waiting for Logic Apps FulfillOrder workflow and Drasi CDC bootstrap..."
  ready=""
  for _ in $(seq 1 150); do
    if [[ -n "$(query_runs_json)" ]]; then
      logs="$(docker compose -f "$demo_dir/docker-compose.yml" --profile app logs logicapp 2>/dev/null || true)"
      if grep -q "Job host started" <<<"$logs"; then
        ready="true"
        break
      fi
    fi
    sleep 2
  done
fi

if [[ -z "$ready" ]]; then
  echo "ERROR: Logic Apps host and Drasi CDC listener did not become ready within timeout." >&2
  dump_host_logs
  exit 1
fi

baseline_runs="$(list_run_ids | tr '\n' ' ')"

echo "==> [Order #1] Creating new order (SKU-100, qty=2, outstanding_balance=45.00, status='created')..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c \
  "INSERT INTO orders (customer_name, sku, quantity, outstanding_balance, status) VALUES ('Ada Lovelace', 'SKU-100', 2, 45.00, 'created');"

run1_id=""
for _ in $(seq 1 30); do
  run1_id="$(find_new_run_id "$baseline_runs")"
  if [[ -n "$run1_id" ]]; then
    break
  fi
  sleep 1
done
if [[ -z "$run1_id" ]]; then
  echo "ERROR: Order #1 did not trigger a new FulfillOrder run." >&2
  dump_host_logs
  exit 1
fi
wait_for_condition "Order #1 ($run1_id) Monitoring View shows Wait_For_Submitted=Running" 20 \
  '[[ "$(get_run_status "$run1_id")" == "Running" && "$(get_action_status "$run1_id" Wait_For_Submitted)" == "Running" ]]'
echo "    Run #1 ($run1_id) Monitoring View shows Wait_For_Submitted = Running!"

echo "==> [Order #1] Submitting order (status='submitted', balance still 45.00 -> waits at Wait_Until_Ready_To_Pick)..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET status = 'submitted' WHERE id = 1001;"

wait_for_condition "Order #1 ($run1_id) Monitoring View shows Wait_For_Submitted=Succeeded and Wait_Until_Ready_To_Pick=Running" 20 \
  '[[ "$(get_action_status "$run1_id" Wait_For_Submitted)" == "Succeeded" && "$(get_action_status "$run1_id" Wait_Until_Ready_To_Pick)" == "Running" ]]'
echo "    Monitoring View shows Wait_For_Submitted = Succeeded, Wait_Until_Ready_To_Pick = Running!"

echo "==> [Order #1] Clearing outstanding_balance = 0 -> triggers Pick_And_Reserve_Inventory..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET outstanding_balance = 0 WHERE id = 1001;"

wait_for_condition "Pick_And_Reserve_Inventory Succeeded, MySQL reserved=2, Postgres status='picked', Wait_For_Shipped=Running" 30 '
  reserved="$(docker compose -f "'"$demo_dir"'/docker-compose.yml" exec -T mysql mysql -N -s -udrasi_user -pdrasi_password Warehouse -e "SELECT reserved FROM inventory WHERE sku='\''SKU-100'\'';" 2>/dev/null | tr -d "[:space:]")"
  pg_status="$(docker compose -f "'"$demo_dir"'/docker-compose.yml" exec -T postgres psql -t -A -U drasi_user -d Commerce -c "SELECT status FROM orders WHERE id=1001;" 2>/dev/null | tr -d "[:space:]")"
  [[ "$reserved" == "2" && "$pg_status" == "picked" && "$(get_action_status "$run1_id" Pick_And_Reserve_Inventory)" == "Succeeded" && "$(get_action_status "$run1_id" Wait_For_Shipped)" == "Running" ]]
'
echo "    Order #1 picked! MySQL SKU-100 reserved=2 (8 available), Postgres status='picked', Wait_For_Shipped = Running."

echo "==> [Order #1] Marking status='shipped'..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET status = 'shipped' WHERE id = 1001;"

wait_for_condition "Order #1 ($run1_id) Monitoring View shows Wait_For_Shipped=Succeeded and Wait_For_Delivered=Running" 20 \
  '[[ "$(get_action_status "$run1_id" Wait_For_Shipped)" == "Succeeded" && "$(get_action_status "$run1_id" Wait_For_Delivered)" == "Running" ]]'
echo "    Monitoring View shows Wait_For_Shipped = Succeeded, Wait_For_Delivered = Running!"

echo "==> [Order #1] Marking status='delivered'..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET status = 'delivered' WHERE id = 1001;"

wait_for_condition "Order #1 ($run1_id) workflow run to finish Succeeded" 25 \
  '[[ "$(get_run_status "$run1_id")" == "Succeeded" && "$(get_action_status "$run1_id" Complete_Order_Fulfillment)" == "Succeeded" ]]'
echo "    Order #1 ($run1_id) workflow run Succeeded!"

known_after_run1="${baseline_runs} ${run1_id}"

echo "==> [Order #2] Creating & submitting Order 1002 (SKU-200, qty=3, balance=0, but MySQL only has on_hand=1)..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c \
  "INSERT INTO orders (customer_name, sku, quantity, outstanding_balance, status) VALUES ('Alan Turing', 'SKU-200', 3, 0, 'submitted');"

run2_id=""
for _ in $(seq 1 30); do
  run2_id="$(find_new_run_id "$known_after_run1")"
  if [[ -n "$run2_id" ]]; then
    break
  fi
  sleep 1
done
if [[ -z "$run2_id" ]]; then
  echo "ERROR: Order #2 did not trigger a new FulfillOrder run." >&2
  dump_host_logs
  exit 1
fi

wait_for_condition "Order #2 ($run2_id) Monitoring View shows Wait_For_Submitted=Succeeded and Wait_Until_Ready_To_Pick=Running" 20 \
  '[[ "$(get_action_status "$run2_id" Wait_For_Submitted)" == "Succeeded" && "$(get_action_status "$run2_id" Wait_Until_Ready_To_Pick)" == "Running" ]]'
echo "    Run #2 ($run2_id) Monitoring View shows Wait_Until_Ready_To_Pick = Running (waiting on MySQL stock for SKU-200)!"

echo "==> [Order #2] Restocking SKU-200 to on_hand=10 in MySQL -> unblocks Pick_And_Reserve_Inventory..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T mysql \
  mysql -udrasi_user -pdrasi_password Warehouse -e "UPDATE inventory SET on_hand = 10 WHERE sku = 'SKU-200';"

wait_for_condition "MySQL SKU-200 reserved=3, Order 1002 status='picked', Wait_For_Shipped=Running" 30 '
  reserved="$(docker compose -f "'"$demo_dir"'/docker-compose.yml" exec -T mysql mysql -N -s -udrasi_user -pdrasi_password Warehouse -e "SELECT reserved FROM inventory WHERE sku='\''SKU-200'\'';" 2>/dev/null | tr -d "[:space:]")"
  pg_status="$(docker compose -f "'"$demo_dir"'/docker-compose.yml" exec -T postgres psql -t -A -U drasi_user -d Commerce -c "SELECT status FROM orders WHERE id=1002;" 2>/dev/null | tr -d "[:space:]")"
  [[ "$reserved" == "3" && "$pg_status" == "picked" && "$(get_action_status "$run2_id" Pick_And_Reserve_Inventory)" == "Succeeded" && "$(get_action_status "$run2_id" Wait_For_Shipped)" == "Running" ]]
'
echo "    Order #2 picked! MySQL SKU-200 reserved=3 (7 available), Wait_For_Shipped = Running."

echo "==> [Order #2] Shipping and delivering Order 1002..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET status = 'shipped' WHERE id = 1002;"
wait_for_condition "Order #2 ($run2_id) Monitoring View shows Wait_For_Shipped=Succeeded and Wait_For_Delivered=Running" 20 \
  '[[ "$(get_action_status "$run2_id" Wait_For_Shipped)" == "Succeeded" && "$(get_action_status "$run2_id" Wait_For_Delivered)" == "Running" ]]'
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET status = 'delivered' WHERE id = 1002;"

wait_for_condition "Order #2 ($run2_id) workflow run to finish Succeeded" 25 \
  '[[ "$(get_run_status "$run2_id")" == "Succeeded" && "$(get_action_status "$run2_id" Complete_Order_Fulfillment)" == "Succeeded" ]]'

echo "==> Smoke test PASSED: Multi-stage continuous-query workflow + MySQL inventory reservation verified end-to-end!"
