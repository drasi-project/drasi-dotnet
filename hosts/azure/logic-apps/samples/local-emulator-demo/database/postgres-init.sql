-- Copyright 2026 The Drasi Authors.
--
-- Licensed under the Apache License, Version 2.0 (the "License");
-- you may not use this file except in compliance with the License.
-- You may obtain a copy of the License at
--
--     http://www.apache.org/licenses/LICENSE-2.0
--
-- Unless required by applicable law or agreed to in writing, software
-- distributed under the License is distributed on an "AS IS" BASIS,
-- WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
-- See the License for the specific language governing permissions and
-- limitations under the License.

\set QUIET on
SET client_min_messages = ERROR;

DO $$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_user WHERE usename = 'drasi_user') THEN
        CREATE USER drasi_user WITH REPLICATION LOGIN PASSWORD 'drasi_password';
    END IF;
END
$$;

GRANT CREATE ON DATABASE "Commerce" TO drasi_user;
GRANT ALL PRIVILEGES ON DATABASE "Commerce" TO drasi_user;

DROP TABLE IF EXISTS orders CASCADE;

CREATE TABLE orders (
    id            SERIAL PRIMARY KEY,
    customer_name VARCHAR(255) NOT NULL,
    sku           VARCHAR(64)  NOT NULL,
    quantity      INTEGER      NOT NULL,
    status        VARCHAR(50)  NOT NULL DEFAULT 'pending_payment'
);

ALTER TABLE orders REPLICA IDENTITY FULL;
ALTER TABLE orders OWNER TO drasi_user;

GRANT USAGE ON SCHEMA public TO drasi_user;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO drasi_user;
GRANT ALL PRIVILEGES ON ALL TABLES IN SCHEMA public TO drasi_user;
GRANT ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public TO drasi_user;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO drasi_user;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_publication WHERE pubname = 'drasi_orders_pub') THEN
        CREATE PUBLICATION drasi_orders_pub FOR TABLE orders;
    END IF;
END
$$;

-- Seed two orders:
-- Order 1001: pending_payment for SKU-100 (warehouse has stock, waiting on payment)
-- Order 1002: paid for SKU-200 (paid, but warehouse only has 1 in stock < 3 needed)
INSERT INTO orders (id, customer_name, sku, quantity, status) VALUES
    (1001, 'Ada Lovelace', 'SKU-100', 2, 'pending_payment'),
    (1002, 'Alan Turing',  'SKU-200', 3, 'paid');

SELECT setval(pg_get_serial_sequence('orders', 'id'), 1002, true);
