# Drasi + Azure Logic Apps Standard: Multi-Stage Order Fulfillment Demo

Run a long-running stateful **Azure Logic Apps Standard** order-fulfillment workflow where every lifecycle state transition—**Created → Submitted → Picked → Shipped → Delivered**—is driven by a live **Drasi** continuous Cypher query across **PostgreSQL** (`orders`) and **MySQL** (`inventory`), persisted locally in **Azurite**.

## Lifecycle & Continuous Queries

1. **`When_Order_Created`** (`onQueryResultChanged` → `orders-created`): Inserting a new row into PostgreSQL `Commerce.orders` starts a new `FulfillOrder` workflow instance.
2. **`Wait_For_Submitted`** (`waitForQueryMatch` → `orders-submitted`): Waits until `o.status = 'submitted'`.
3. **`Wait_Until_Ready_To_Pick`** (`waitForQueryMatch` → `orders-ready-to-pick`): Joins PostgreSQL `orders` with MySQL `inventory` on `sku` (`FULFILLED_FROM`) and waits until:
   - `o.status = 'submitted'`
   - `o.outstanding_balance <= 0` (zero outstanding balance on the order)
   - `(i.on_hand - i.reserved) >= o.quantity` (sufficient unreserved stock in the warehouse)
4. **`Pick_And_Reserve_Inventory`** (`HTTP POST /reserve`): Atomically increments `inventory.reserved` in MySQL `Warehouse.inventory` and updates `orders.status = 'picked'` in PostgreSQL.
5. **`Wait_For_Shipped`** (`waitForQueryMatch` → `orders-shipped`): Waits until `o.status = 'shipped'`.
6. **`Wait_For_Delivered`** (`waitForQueryMatch` → `orders-delivered`): Waits until `o.status = 'delivered'`, then completes the workflow (`Complete_Order_Fulfillment`).

### Seeded Warehouse Stock (`MySQL`)

| SKU | Warehouse | `on_hand` | `reserved` | Available (`on_hand - reserved`) |
|---|---|---|---|---|
| `SKU-100` | `west-us-1` | `10` | `0` | `10` |
| `SKU-200` | `east-us-2` | `1` | `0` | `1` (use to test waiting on restock) |

---

## Continuous Queries & Sources (`drasi.yaml`)

```yaml
id: order-fulfillment-demo

plugins:
  - source/postgres
  - bootstrap/postgres
  - source/mysql
  - bootstrap/mysql

sources:
  - kind: postgres
    id: orders-db
    host: ${POSTGRES_HOST:-localhost}
    port: ${POSTGRES_PORT:-5844}
    database: Commerce
    user: drasi_user
    password: drasi_password
    sslMode: prefer
    tables: [orders]
    slotName: drasi_fulfillment_slot
    publicationName: drasi_orders_pub
    tableKeys:
      - table: orders
        keyColumns: [id]
    bootstrap:
      kind: postgres
      host: ${POSTGRES_HOST:-localhost}
      port: ${POSTGRES_PORT:-5844}
      database: Commerce
      user: drasi_user
      password: drasi_password
      sslMode: prefer
      tables: [orders]
      slotName: drasi_fulfillment_slot
      publicationName: drasi_orders_pub
      tableKeys:
        - table: orders
          keyColumns: [id]

  - kind: mysql
    id: warehouse-db
    host: ${MYSQL_HOST:-localhost}
    port: ${MYSQL_PORT:-3320}
    database: Warehouse
    user: drasi_user
    password: drasi_password
    sslMode: disabled
    tables: [inventory]
    tableKeys:
      - table: inventory
        keyColumns: [sku]
    bootstrap:
      kind: mysql
      host: ${MYSQL_HOST:-localhost}
      port: ${MYSQL_PORT:-3320}
      database: Warehouse
      user: drasi_user
      password: drasi_password
      sslMode: disabled
      tables: [inventory]
      tableKeys:
        - table: inventory
          keyColumns: [sku]

queries:
  - id: orders-created
    language: cypher
    sources: [orders-db]
    query: |
      MATCH (o:orders)
      RETURN o.id AS orderId, o.customer_name AS customerName, o.sku AS sku,
             o.quantity AS quantity, o.outstanding_balance AS outstandingBalance, o.status AS status

  - id: orders-submitted
    language: cypher
    sources: [orders-db]
    query: |
      MATCH (o:orders) WHERE o.status = 'submitted'
      RETURN o.id AS orderId, o.customer_name AS customerName, o.sku AS sku,
             o.quantity AS quantity, o.outstanding_balance AS outstandingBalance, o.status AS status

  - id: orders-ready-to-pick
    language: cypher
    sources: [orders-db, warehouse-db]
    joins:
      - id: FULFILLED_FROM
        keys:
          - label: orders
            property: sku
          - label: inventory
            property: sku
    query: |
      MATCH (o:orders)-[:FULFILLED_FROM]->(i:inventory)
      WHERE o.status = 'submitted'
        AND o.outstanding_balance <= 0
        AND (i.on_hand - i.reserved) >= o.quantity
      RETURN o.id AS orderId, o.customer_name AS customerName, o.sku AS sku,
             o.quantity AS quantity, i.warehouse AS warehouse,
             i.on_hand AS onHand, i.reserved AS reserved,
             (i.on_hand - i.reserved) AS availableStock

  - id: orders-shipped
    language: cypher
    sources: [orders-db]
    query: |
      MATCH (o:orders) WHERE o.status = 'shipped'
      RETURN o.id AS orderId, o.customer_name AS customerName, o.sku AS sku,
             o.quantity AS quantity, o.status AS status

  - id: orders-delivered
    language: cypher
    sources: [orders-db]
    query: |
      MATCH (o:orders) WHERE o.status = 'delivered'
      RETURN o.id AS orderId, o.customer_name AS customerName, o.sku AS sku,
             o.quantity AS quantity, o.status AS status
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
        "configPath": "drasi.yaml",
        "enablePersistentStorage": true,
        "recoveryPolicy": "SkipGap",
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
      "When_Order_Created": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "queryId": "orders-created",
            "changeTypes": ["ADD"],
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
      "Wait_For_Submitted": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "queryId": "orders-submitted",
            "matchField": "orderId",
            "matchValue": "@{triggerBody()?['after']?['orderId']}",
            "timeoutSeconds": 240
          },
          "serviceProviderConfiguration": {
            "connectionName": "drasi",
            "operationId": "waitForQueryMatch",
            "serviceProviderId": "/serviceProviders/drasi"
          }
        },
        "runAfter": {}
      },
      "Wait_Until_Ready_To_Pick": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "queryId": "orders-ready-to-pick",
            "matchField": "orderId",
            "matchValue": "@{triggerBody()?['after']?['orderId']}",
            "timeoutSeconds": 240
          },
          "serviceProviderConfiguration": {
            "connectionName": "drasi",
            "operationId": "waitForQueryMatch",
            "serviceProviderId": "/serviceProviders/drasi"
          }
        },
        "runAfter": {
          "Wait_For_Submitted": ["Succeeded"]
        }
      },
      "Pick_And_Reserve_Inventory": {
        "type": "Http",
        "inputs": {
          "method": "POST",
          "uri": "@{appsetting('WAREHOUSE_API_URL')}/reserve",
          "headers": { "Content-Type": "application/json" },
          "body": {
            "orderId": "@body('Wait_Until_Ready_To_Pick')?['orderId']",
            "sku": "@body('Wait_Until_Ready_To_Pick')?['sku']",
            "quantity": "@body('Wait_Until_Ready_To_Pick')?['quantity']"
          }
        },
        "runAfter": {
          "Wait_Until_Ready_To_Pick": ["Succeeded"]
        }
      },
      "Wait_For_Shipped": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "queryId": "orders-shipped",
            "matchField": "orderId",
            "matchValue": "@{triggerBody()?['after']?['orderId']}",
            "timeoutSeconds": 240
          },
          "serviceProviderConfiguration": {
            "connectionName": "drasi",
            "operationId": "waitForQueryMatch",
            "serviceProviderId": "/serviceProviders/drasi"
          }
        },
        "runAfter": {
          "Pick_And_Reserve_Inventory": ["Succeeded"]
        }
      },
      "Wait_For_Delivered": {
        "type": "ServiceProvider",
        "inputs": {
          "parameters": {
            "queryId": "orders-delivered",
            "matchField": "orderId",
            "matchValue": "@{triggerBody()?['after']?['orderId']}",
            "timeoutSeconds": 240
          },
          "serviceProviderConfiguration": {
            "connectionName": "drasi",
            "operationId": "waitForQueryMatch",
            "serviceProviderId": "/serviceProviders/drasi"
          }
        },
        "runAfter": {
          "Wait_For_Shipped": ["Succeeded"]
        }
      },
      "Complete_Order_Fulfillment": {
        "type": "Compose",
        "inputs": {
          "orderId": "@triggerBody()?['after']?['orderId']",
          "customerName": "@triggerBody()?['after']?['customerName']",
          "sku": "@body('Wait_Until_Ready_To_Pick')?['sku']",
          "quantity": "@body('Wait_Until_Ready_To_Pick')?['quantity']",
          "warehouse": "@body('Pick_And_Reserve_Inventory')?['warehouse']",
          "reservedStock": "@body('Pick_And_Reserve_Inventory')?['reserved']",
          "remainingAvailableStock": "@body('Pick_And_Reserve_Inventory')?['availableAfterReservation']",
          "status": "@body('Wait_For_Delivered')?['status']"
        },
        "runAfter": {
          "Wait_For_Delivered": ["Succeeded"]
        }
      }
    },
    "outputs": {
      "fulfillment": {
        "type": "Object",
        "value": "@outputs('Complete_Order_Fulfillment')"
      }
    }
  },
  "kind": "Stateful"
}
```

---

## Run Locally & Watch in VS Code

### Start Local Host (`func start` + VS Code Monitoring View)

```bash
cd hosts/azure/logic-apps/samples/local-emulator-demo
./scripts/run-demo.sh reset   # optional: start from clean database volumes
./scripts/run-demo.sh func
```

In VS Code, right-click **`FulfillOrder/workflow.json`** → **`Overview`**, then click the **`Running`** run ID under **Runs history** to open the Monitoring View. Click **`↻ Refresh`** in the top-left toolbar of the Monitoring View tab after each SQL update below to see the completed green checkmarks and the active **`In progress`** step advance.

### Drive State Transitions Step-by-Step

In a second terminal (`hosts/azure/logic-apps/samples/local-emulator-demo`):

```bash
# 1. Create a new order (id=1001, qty=2 of SKU-100, $45.00 unpaid balance)
#    -> Starts FulfillOrder; pauses at Wait_For_Submitted
docker compose exec postgres psql -U drasi_user -d Commerce -c \
  "INSERT INTO orders (customer_name, sku, quantity, outstanding_balance, status) VALUES ('Ada Lovelace', 'SKU-100', 2, 45.00, 'created');"

# 2. Submit the order
#    -> Wait_For_Submitted turns green; pauses at Wait_Until_Ready_To_Pick (outstanding_balance is still 45.00)
docker compose exec postgres psql -U drasi_user -d Commerce -c \
  "UPDATE orders SET status = 'submitted' WHERE id = 1001;"

# 3. Clear the outstanding balance to 0
#    -> Cross-DB join `orders-ready-to-pick` matches!
#    -> Pick_And_Reserve_Inventory reserves 2 units in MySQL (reserved=2) & sets orders.status='picked'
#    -> Pauses at Wait_For_Shipped
docker compose exec postgres psql -U drasi_user -d Commerce -c \
  "UPDATE orders SET outstanding_balance = 0 WHERE id = 1001;"

#    Verify MySQL inventory reservation (on_hand=10, reserved=2):
docker compose exec mysql mysql -udrasi_user -pdrasi_password Warehouse -e \
  "SELECT sku, warehouse, on_hand, reserved, (on_hand - reserved) AS available FROM inventory;"

# 4. Ship the order -> Wait_For_Shipped turns green; pauses at Wait_For_Delivered
docker compose exec postgres psql -U drasi_user -d Commerce -c \
  "UPDATE orders SET status = 'shipped' WHERE id = 1001;"

# 5. Deliver the order -> Wait_For_Delivered & Complete_Order_Fulfillment turn green (Succeeded!)
docker compose exec postgres psql -U drasi_user -d Commerce -c \
  "UPDATE orders SET status = 'delivered' WHERE id = 1001;"
```

### Automated End-to-End Smoke Test (Docker Compose)

```bash
./scripts/smoke-test.sh
```
