#!/usr/bin/env bash
# End-to-end automated smoke test against the local Logic Apps Standard + Azurite emulator.
# Starts Azurite + containerized Logic Apps host, pushes a sensor event into IngestChange,
# and verifies OnQueryMatch executes a Succeeded stateful workflow run.

set -euo pipefail

demo_dir="$(cd "$(dirname "$0")/.." && pwd)"
export LOGICAPP_PORT="${LOGICAPP_PORT:-17071}"
export AZURITE_BLOB_PORT="${AZURITE_BLOB_PORT:-20000}"
export AZURITE_QUEUE_PORT="${AZURITE_QUEUE_PORT:-20001}"
export AZURITE_TABLE_PORT="${AZURITE_TABLE_PORT:-20002}"

base_url="http://127.0.0.1:${LOGICAPP_PORT}"
master_key="${LOGICAPP_MASTER_KEY:-drasi-local-emulator-master-key}"

cleanup() {
  docker compose -f "$demo_dir/docker-compose.yml" --profile app down --volumes >/dev/null 2>&1 || true
}
trap cleanup EXIT

echo "==> Starting Azurite + Logic Apps Standard emulator stack..."
docker compose -f "$demo_dir/docker-compose.yml" --profile app up -d --build

echo "==> Waiting for Logic Apps workflow management endpoint..."
callback_url=""
for _ in $(seq 1 90); do
  resp="$(curl -fsS -X POST \
    "${base_url}/runtime/webhooks/workflow/api/management/workflows/IngestChange/triggers/manual/listCallbackUrl?api-version=2020-05-01-preview&code=${master_key}" \
    -H "Content-Length: 0" 2>/dev/null || true)"
  if [[ -n "$resp" ]]; then
    callback_url="$(python3 -c 'import sys,json; d=json.loads(sys.stdin.read()); print(d.get("value",""))' <<<"$resp" 2>/dev/null || true)"
    if [[ -n "$callback_url" ]]; then
      break
    fi
  fi
  sleep 2
done

if [[ -z "$callback_url" ]]; then
  echo "ERROR: Logic Apps host did not expose IngestChange callback URL within timeout." >&2
  docker compose -f "$demo_dir/docker-compose.yml" --profile app logs >&2
  exit 1
fi

# Rewrite internal container hostname if returned as localhost:80
callback_url="$(python3 -c 'import sys,urllib.parse as u; p=u.urlsplit(sys.argv[1]); print(u.urlunsplit(("http","127.0.0.1:"+sys.argv[2],p.path,p.query,p.fragment)))' "$callback_url" "$LOGICAPP_PORT")"

echo "==> Posting sensor reading (temperature=88 > 75) to IngestChange..."
ingest_resp="$(curl -fsS -X POST "$callback_url" \
  -H "Content-Type: application/json" \
  -d '{"operation":"Insert","id":"sensor-42","temperature":88}')"
echo "    Ingest response: $ingest_resp"

echo "==> Polling OnQueryMatch stateful workflow run history..."
succeeded_run=""
for _ in $(seq 1 45); do
  runs_json="$(curl -fsS \
    "${base_url}/runtime/webhooks/workflow/api/management/workflows/OnQueryMatch/runs?api-version=2020-05-01-preview&code=${master_key}" 2>/dev/null || true)"
  if [[ -n "$runs_json" ]]; then
    succeeded_run="$(python3 -c '
import sys, json
data = json.loads(sys.stdin.read())
for r in data.get("value", []):
    status = r.get("properties", {}).get("status")
    if status == "Succeeded":
        print(r.get("name", "found"))
        break
' <<<"$runs_json" 2>/dev/null || true)"
    if [[ -n "$succeeded_run" ]]; then
      break
    fi
  fi
  sleep 1
done

if [[ -z "$succeeded_run" ]]; then
  echo "ERROR: OnQueryMatch did not record a Succeeded run within timeout." >&2
  docker compose -f "$demo_dir/docker-compose.yml" --profile app logs >&2
  exit 1
fi

echo "==> Smoke test PASSED: OnQueryMatch completed stateful run '$succeeded_run'."
