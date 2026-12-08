# Drasi + Azure Logic Apps Standard: PostgreSQL + MySQL Order Fulfillment Demo

Run a stateful **Azure Logic Apps Standard** order-fulfillment workflow driven by a live **Drasi** continuous Cypher join across **PostgreSQL** (`orders`) and **MySQL** (`inventory`), persisted locally in **Azurite**—no Azure subscription required.

## Scenario

Two operational databases stream changes into an embedded Drasi engine hosted inside Logic Apps Standard:

- **PostgreSQL (`Commerce.orders`)**: Customer orders (`id`, `customer_name`, `sku`, `quantity`, `status`).
- **MySQL (`Warehouse.inventory`)**: Warehouse stock levels (`sku`, `warehouse`, `on_hand`).

Drasi joins `orders` and `inventory` on `sku` via a synthetic `FULFILLED_FROM` relationship and continuously watches for **paid orders that have enough stock on hand**:

```cypher
MATCH (o:orders)-[:FULFILLED_FROM]->(i:inventory)
WHERE o.status = 'paid' AND i.on_hand >= o.quantity
RETURN
  o.id AS orderId,
  o.customer_name AS customerName,
  o.sku AS sku,
  o.quantity AS quantity,
  i.warehouse AS warehouse,
  i.on_hand AS availableStock
```

Whenever an order becomes fulfillable—**either** because payment clears in PostgreSQL **or** because inventory is restocked in MySQL—the built-in Drasi `onQueryResultChanged` trigger fires the **`FulfillOrder`** Logic Apps workflow.

### Seeded Starting Data

Neither seeded order matches at startup, so you can trigger fulfillment from either database:

| Order (`PostgreSQL`) | SKU | Needed | Order Status | Warehouse Stock (`MySQL`) | Ready to Ship? |
|---|---|---|---|---|---|
| `1001` (Ada Lovelace) | `SKU-100` | `2` | `pending_payment` | `10` (`west-us-1`) | Waiting on payment in PostgreSQL |
| `1002` (Alan Turing) | `SKU-200` | `3` | `paid` | `1` (`east-us-2`) | Waiting on restock in MySQL |

---

## Continuous Query, Sources & Connection Setup

### `drasi.json`

```json
{
  "id": "order-fulfillment-demo",
  "plugins": [
    "source/postgres",
    "bootstrap/postgres",
    "source/mysql",
    "bootstrap/mysql"
  ],
  "sources": [
    {
      "kind": "postgres",
      "id": "orders-db",
      "host": { "kind": "EnvironmentVariable", "name": "POSTGRES_HOST", "default": "localhost" },
      "port": { "kind": "EnvironmentVariable", "name": "POSTGRES_PORT", "default": "5844" },
      "database": "Commerce",
      "user": "drasi_user",
      "password": "drasi_password",
      "sslMode": "prefer",
      "tables": ["orders"],
      "slotName": "drasi_fulfillment_slot",
      "publicationName": "drasi_orders_pub",
      "tableKeys": [{ "table": "orders", "keyColumns": ["id"] }],
      "bootstrap": {
        "kind": "postgres",
        "host": { "kind": "EnvironmentVariable", "name": "POSTGRES_HOST", "default": "localhost" },
        "port": { "kind": "EnvironmentVariable", "name": "POSTGRES_PORT", "default": "5844" },
        "database": "Commerce",
        "user": "drasi_user",
        "password": "drasi_password",
        "sslMode": "prefer",
        "tables": ["orders"],
        "slotName": "drasi_fulfillment_slot",
        "publicationName": "drasi_orders_pub",
        "tableKeys": [{ "table": "orders", "keyColumns": ["id"] }]
      }
    },
    {
      "kind": "mysql",
      "id": "warehouse-db",
      "host": { "kind": "EnvironmentVariable", "name": "MYSQL_HOST", "default": "localhost" },
      "port": { "kind": "EnvironmentVariable", "name": "MYSQL_PORT", "default": "3320" },
      "database": "Warehouse",
      "user": "drasi_user",
      "password": "drasi_password",
      "sslMode": "disabled",
      "tables": ["inventory"],
      "tableKeys": [{ "table": "inventory", "keyColumns": ["sku"] }],
      "bootstrap": {
        "kind": "mysql",
        "host": { "kind": "EnvironmentVariable", "name": "MYSQL_HOST", "default": "localhost" },
        "port": { "kind": "EnvironmentVariable", "name": "MYSQL_PORT", "default": "3320" },
        "database": "Warehouse",
        "user": "drasi_user",
        "password": "drasi_password",
        "sslMode": "disabled",
        "tables": ["inventory"],
        "tableKeys": [{ "table": "inventory", "keyColumns": ["sku"] }]
      }
    }
  ],
  "queries": [
    {
      "id": "orders-ready-to-ship",
      "language": "cypher",
      "sources": ["orders-db", "warehouse-db"],
      "joins": [
        {
          "id": "FULFILLED_FROM",
          "keys": [
            { "label": "orders", "property": "sku" },
            { "label": "inventory", "property": "sku" }
          ]
        }
      ],
      "query": "MATCH (o:orders)-[:FULFILLED_FROM]->(i:inventory) WHERE o.status = 'paid' AND i.on_hand >= o.quantity RETURN o.id AS orderId, o.customer_name AS customerName, o.sku AS sku, o.quantity AS quantity, i.warehouse AS warehouse, i.on_hand AS availableStock"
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
        "engineId": "order-fulfillment-demo",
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

## Workflow Definition (`FulfillOrder/workflow.json`)

```json
{
  "definition": {
    "$schema": "https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#",
    "contentVersion": "1.0.0.0",
    "triggers": {
      "When_Order_Is_Ready_To_Ship": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "queryId": "orders-ready-to-ship",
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
      "Build_Fulfillment_Dispatch": {
        "type": "Compose",
        "inputs": {
          "event": "@triggerBody()?['type']",
          "orderId": "@coalesce(triggerBody()?['after']?['orderId'], triggerBody()?['before']?['orderId'])",
          "customerName": "@coalesce(triggerBody()?['after']?['customerName'], triggerBody()?['before']?['customerName'])",
          "sku": "@coalesce(triggerBody()?['after']?['sku'], triggerBody()?['before']?['sku'])",
          "quantity": "@coalesce(triggerBody()?['after']?['quantity'], triggerBody()?['before']?['quantity'])",
          "warehouse": "@coalesce(triggerBody()?['after']?['warehouse'], triggerBody()?['before']?['warehouse'])",
          "availableStock": "@triggerBody()?['after']?['availableStock']",
          "sequence": "@triggerBody()?['sequence']"
        },
        "runAfter": {}
      }
    },
    "outputs": {
      "fulfillment": {
        "type": "Object",
        "value": "@outputs('Build_Fulfillment_Dispatch')"
      }
    }
  },
  "kind": "Stateful"
}
```

---

## Run Locally

### Option A: Zero-Install Docker Compose Stack

Starts Azurite, PostgreSQL (`Commerce`), MySQL (`Warehouse`), and the containerized Logic Apps Standard runtime (which automatically downloads the Drasi `postgres` and `mysql` plugins on first start):

```bash
cd hosts/azure/logic-apps/samples/local-emulator-demo
./scripts/run-demo.sh docker
```

Or run the self-contained end-to-end smoke test:

```bash
./scripts/smoke-test.sh
```

### Option B: Local `func start` + VS Code Logic Apps Designer

Starts Azurite, PostgreSQL, and MySQL in Docker while running the Logic Apps Standard host natively via `func start`:

```bash
cd hosts/azure/logic-apps/samples/local-emulator-demo
./scripts/run-demo.sh func
```

---

## Play With the Cross-Database Join

With the demo running on `http://localhost:7071`, open a second terminal in `hosts/azure/logic-apps/samples/local-emulator-demo`:

```bash
# 1. Trigger fulfillment from PostgreSQL: mark Order 1001 as paid (SKU-100 already has 10 in stock in MySQL)
docker compose exec postgres \
  psql -U drasi_user -d Commerce -c "UPDATE orders SET status = 'paid' WHERE id = 1001;"

# 2. Trigger fulfillment from MySQL: restock SKU-200 to 10 units (Order 1002 is already paid in PostgreSQL)
docker compose exec mysql \
  mysql -udrasi_user -pdrasi_password Warehouse -e "UPDATE inventory SET on_hand = 10 WHERE sku = 'SKU-200';"

# 3. Insert a brand-new paid order in PostgreSQL for stocked SKU-100
docker compose exec postgres \
  psql -U drasi_user -d Commerce -c "INSERT INTO orders (customer_name, sku, quantity, status) VALUES ('Grace Hopper', 'SKU-100', 1, 'paid');"

# 4. Inspect Succeeded FulfillOrder workflow runs in Logic Apps Standard
curl -s "http://localhost:7071/runtime/webhooks/workflow/api/management/workflows/FulfillOrder/runs?api-version=2020-05-01-preview&code=drasi-local-emulator-master-key" \
  | python3 -m json.tool
```
