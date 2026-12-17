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

USE Warehouse;

DROP TABLE IF EXISTS inventory;

CREATE TABLE inventory (
    sku           VARCHAR(64)  NOT NULL PRIMARY KEY,
    warehouse     VARCHAR(64)  NOT NULL,
    on_hand       INT          NOT NULL DEFAULT 0,
    reserved      INT          NOT NULL DEFAULT 0
);

INSERT INTO inventory (sku, warehouse, on_hand, reserved) VALUES
    ('SKU-100', 'west-us-1', 10, 0),
    ('SKU-200', 'east-us-2', 1, 0);

GRANT SELECT, INSERT, UPDATE, DELETE ON Warehouse.* TO 'drasi_user'@'%';
GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'drasi_user'@'%';
FLUSH PRIVILEGES;
