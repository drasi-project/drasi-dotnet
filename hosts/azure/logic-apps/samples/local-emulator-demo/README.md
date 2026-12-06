# Drasi + Azure Logic Apps Standard Local Emulator Demo

Run a complete Logic Apps Standard workflow triggered by a Drasi continuous Cypher query locally using the **Azurite** storage emulator—no Azure subscription required.

## How It Works

1. **`drasi.json`** defines an in-process `sensor-events` source and a `high-temperature` continuous Cypher query (`temperature > 75`).
2. **`IngestChange`** (Stateless workflow) exposes an HTTP `POST` endpoint and pushes sensor changes into Drasi with the built-in `pushGraphChange` action.
3. **`OnQueryMatch`** (Stateful workflow, persisted in Azurite) listens on the built-in `onQueryResultChanged` push trigger and formats each `ADD`, `UPDATE`, or `DELETE` diff.

---

## Continuous Query & Connection Setup

### `drasi.json`

```json
{
  "id": "emulator-demo",
  "sources": [{ "id": "sensor-events" }],
  "queries": [
    {
      "id": "high-temperature",
      "language": "cypher",
      "query": "MATCH (s:Sensor) WHERE s.temperature > 75 RETURN s.id AS sensorId, s.temperature AS temperature",
      "sources": ["sensor-events"]
    }
  ]
}
```

### `connections.json`

```json
{
  "serviceProviderConnections": {
    "drasi": {
      "displayName": "Embedded Drasi Engine",
      "parameterSetName": "embedded",
      "parameterValues": {
        "engineId": "emulator-demo",
        "configPath": "drasi.json",
        "enablePersistentStorage": true,
        "recoveryPolicy": "Strict",
        "enableLeaderElection": true
      },
      "serviceProvider": {
        "id": "/serviceProviders/drasi"
      }
    }
  },
  "managedApiConnections": {}
}
```

---

## Workflow Definitions

### 1. Trigger Reaction Workflow (`OnQueryMatch/workflow.json`)

```json
{
  "definition": {
    "$schema": "https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#",
    "contentVersion": "1.0.0.0",
    "triggers": {
      "When_High_Temperature_Changes": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "queryId": "high-temperature",
            "changeTypes": ["ADD", "UPDATE", "DELETE"],
            "includeInitialSnapshot": false
          },
          "serviceProviderConfiguration": {
            "connectionName": "drasi",
            "operationId": "onQueryResultChanged",
            "serviceProviderId": "/serviceProviders/drasi"
          }
        },
        "splitOn": "@triggerOutputs()?['body']"
      }
    },
    "actions": {
      "Format_Diff": {
        "type": "Compose",
        "inputs": {
          "changeType": "@triggerBody()?['type']",
          "sensorId": "@coalesce(triggerBody()?['after']?['sensorId'], triggerBody()?['before']?['sensorId'])",
          "beforeTemp": "@triggerBody()?['before']?['temperature']",
          "afterTemp": "@triggerBody()?['after']?['temperature']",
          "sequence": "@triggerBody()?['sequence']"
        },
        "runAfter": {}
      }
    },
    "outputs": {
      "diff": {
        "type": "Object",
        "value": "@outputs('Format_Diff')"
      }
    }
  },
  "kind": "Stateful"
}
```

### 2. HTTP Ingest Workflow (`IngestChange/workflow.json`)

```json
{
  "definition": {
    "$schema": "https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#",
    "contentVersion": "1.0.0.0",
    "triggers": {
      "manual": {
        "type": "Request",
        "kind": "Http",
        "inputs": { "method": "POST" }
      }
    },
    "actions": {
      "Push_Sensor_Change": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "sourceId": "sensor-events",
            "operation": "@coalesce(triggerBody()?['operation'], 'Insert')",
            "elementType": "Node",
            "id": "@triggerBody()?['id']",
            "labels": ["Sensor"],
            "properties": {
              "id": "@triggerBody()?['id']",
              "temperature": "@triggerBody()?['temperature']"
            }
          },
          "serviceProviderConfiguration": {
            "connectionName": "drasi",
            "operationId": "pushGraphChange",
            "serviceProviderId": "/serviceProviders/drasi"
          }
        },
        "runAfter": {}
      },
      "Respond_Accepted": {
        "type": "Response",
        "kind": "Http",
        "inputs": {
          "statusCode": 202,
          "body": "@body('Push_Sensor_Change')"
        },
        "runAfter": {
          "Push_Sensor_Change": ["Succeeded"]
        }
      }
    },
    "outputs": {}
  },
  "kind": "Stateless"
}
```

---

## Run Locally

### Option A: Zero-Install Docker Emulator (Azurite + Logic Apps Standard Container)

Requires only Docker:

```bash
cd hosts/azure/logic-apps/samples/local-emulator-demo
./scripts/run-demo.sh docker
```

Or run the automated end-to-end smoke test:

```bash
./scripts/smoke-test.sh
```

### Option B: Local `func start` + VS Code Logic Apps Designer

Requires Docker (for Azurite), Rust, .NET 8 SDK, and Azure Functions Core Tools v4 (`func`):

```bash
cd hosts/azure/logic-apps/samples/local-emulator-demo
./scripts/run-demo.sh func
```

You can also open `hosts/azure/logic-apps/samples/local-emulator-demo` in **VS Code** with the **Azure Logic Apps (Standard)** extension to view the visual workflow designer and inspect stateful run history stored in Azurite.

---

## Send a Test Event

Once the host is listening on `http://localhost:7071`:

```bash
# 1. Fetch the local HTTP trigger callback URL (in Docker mode, pass ?api-version=2020-05-01-preview&code=drasi-local-emulator-master-key)
CALLBACK_URL=$(curl -s -X POST \
  "http://localhost:7071/runtime/webhooks/workflow/api/management/workflows/IngestChange/triggers/manual/listCallbackUrl?api-version=2020-05-01-preview&code=drasi-local-emulator-master-key" \
  -H "Content-Length: 0" \
  | python3 -c "import sys,json; print(json.load(sys.stdin)['value'])")

# 2. Push a sensor reading that crosses the > 75 threshold (emits ADD)
curl -X POST "$CALLBACK_URL" \
  -H "Content-Type: application/json" \
  -d '{"operation": "Insert", "id": "sensor-1", "temperature": 82}'

# 3. Inspect OnQueryMatch stateful workflow runs
curl -s "http://localhost:7071/runtime/webhooks/workflow/api/management/workflows/OnQueryMatch/runs?api-version=2020-05-01-preview&code=drasi-local-emulator-master-key" \
  | python3 -m json.tool
```
