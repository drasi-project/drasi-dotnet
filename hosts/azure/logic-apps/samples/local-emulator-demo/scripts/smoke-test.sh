#!/usr/bin/env bash
# End-to-end automated smoke test for the PostgreSQL + MySQL Order Fulfillment Logic Apps demo.
#
# Verifies both sides of the cross-database CDC join (`orders-ready-to-ship`):
#   1. PostgreSQL CDC: Marking Order 1001 as 'paid' (SKU-100 already has stock in MySQL) triggers FulfillOrder.
#   2. MySQL CDC:      Restocking SKU-200 in MySQL (Order 1002 is already 'paid' in Postgres) triggers a second FulfillOrder run.

set -euo pipefail

demo_dir="$(cd "$(dirname "$0")/.." && pwd)"
export COMPOSE_PROJECT_NAME="${COMPOSE_PROJECT_NAME:-drasi-logicapps-smoke}"
export LOGICAPP_PORT="${LOGICAPP_PORT:-17071}"
export AZURITE_BLOB_PORT="${AZURITE_BLOB_PORT:-20000}"
export AZURITE_QUEUE_PORT="${AZURITE_QUEUE_PORT:-20001}"
export AZURITE_TABLE_PORT="${AZURITE_TABLE_PORT:-20002}"
export POSTGRES_PORT="${POSTGRES_PORT:-15844}"
export MYSQL_PORT="${MYSQL_PORT:-13320}"

base_url="http://127.0.0.1:${LOGICAPP_PORT}"
master_key="${LOGICAPP_MASTER_KEY:-drasi-local-emulator-master-key}"

cleanup() {
  docker compose -f "$demo_dir/docker-compose.yml" --profile app down --volumes >/dev/null 2>&1 || true
}
trap cleanup EXIT

count_succeeded_runs() {
  local runs_json
  runs_json="$(curl -fsS \
    "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs?api-version=2020-05-01-preview&code=${master_key}" 2>/dev/null || true)"
  if [[ -z "$runs_json" ]]; then
    echo "0"
    return
  fi
  python3 -c '
import sys, json
data = json.loads(sys.stdin.read())
print(sum(1 for r in data.get("value", []) if r.get("properties", {}).get("status") == "Succeeded"))
' <<<"$runs_json" 2>/dev/null || echo "0"
}

echo "==> Starting Azurite + PostgreSQL + MySQL + Logic Apps Standard stack..."
docker compose -f "$demo_dir/docker-compose.yml" --profile app up -d --build

echo "==> Waiting for Logic Apps FulfillOrder workflow and Drasi CDC bootstrap (plugin download + initial snapshot)..."
ready=""
for _ in $(seq 1 150); do
  if curl -fsS \
    "${base_url}/runtime/webhooks/workflow/api/management/workflows/FulfillOrder?api-version=2020-05-01-preview&code=${master_key}" >/dev/null 2>&1; then
    logs="$(docker compose -f "$demo_dir/docker-compose.yml" --profile app logs logicapp 2>/dev/null || true)"
    if grep -q "Job host started" <<<"$logs"; then
      ready="true"
      break
    fi
  fi
  sleep 2
done

if [[ -z "$ready" ]]; then
  echo "ERROR: Logic Apps host and Drasi CDC listener did not become ready within timeout." >&2
  docker compose -f "$demo_dir/docker-compose.yml" --profile app logs >&2
  exit 1
fi

echo "==> Step 1 (PostgreSQL CDC): Marking Order 1001 as 'paid' in Commerce.orders..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET status = 'paid' WHERE id = 1001;"

echo "==> Waiting for FulfillOrder workflow run #1 (from PostgreSQL update joined with MySQL stock)..."
run1_ok=""
for _ in $(seq 1 45); do
  if [[ "$(count_succeeded_runs)" -ge 1 ]]; then
    run1_ok="true"
    break
  fi
  sleep 1
done

if [[ -z "$run1_ok" ]]; then
  echo "ERROR: FulfillOrder did not complete run #1 after PostgreSQL update." >&2
  docker compose -f "$demo_dir/docker-compose.yml" --profile app logs logicapp >&2
  exit 1
fi
echo "    FulfillOrder run #1 Succeeded!"

echo "==> Step 2 (MySQL CDC): Restocking SKU-200 to 10 units in Warehouse.inventory..."
docker compose -f "$demo_dir/docker-compose.yml" exec -T mysql \
  mysql -udrasi_user -pdrasi_password Warehouse -e "UPDATE inventory SET on_hand = 10 WHERE sku = 'SKU-200';"

echo "==> Waiting for FulfillOrder workflow run #2 (from MySQL restock joined with paid PostgreSQL Order 1002)..."
run2_ok=""
for _ in $(seq 1 45); do
  if [[ "$(count_succeeded_runs)" -ge 2 ]]; then
    run2_ok="true"
    break
  fi
  sleep 1
done

if [[ -z "$run2_ok" ]]; then
  echo "ERROR: FulfillOrder did not complete run #2 after MySQL inventory restock." >&2
  docker compose -f "$demo_dir/docker-compose.yml" --profile app logs logicapp >&2
  exit 1
fi

echo "==> Smoke test PASSED: Both PostgreSQL and MySQL CDC join updates triggered Succeeded FulfillOrder workflow runs."
