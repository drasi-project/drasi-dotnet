// Copyright 2026 The Drasi Authors.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using MySqlConnector;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

var mysqlHost = Environment.GetEnvironmentVariable("MYSQL_HOST") ?? "localhost";
var mysqlPort = int.TryParse(Environment.GetEnvironmentVariable("MYSQL_PORT"), out var mp) ? mp : 3320;
var mysqlConnString = new MySqlConnectionStringBuilder
{
    Server = mysqlHost,
    Port = (uint)mysqlPort,
    Database = "Warehouse",
    UserID = "drasi_user",
    Password = "drasi_password",
    SslMode = MySqlSslMode.None,
    AllowPublicKeyRetrieval = true,
}.ConnectionString;

var pgHost = Environment.GetEnvironmentVariable("POSTGRES_HOST") ?? "localhost";
var pgPort = int.TryParse(Environment.GetEnvironmentVariable("POSTGRES_PORT"), out var pp) ? pp : 5844;
var pgConnString = new NpgsqlConnectionStringBuilder
{
    Host = pgHost,
    Port = pgPort,
    Database = "Commerce",
    Username = "drasi_user",
    Password = "drasi_password",
    SslMode = SslMode.Disable,
}.ConnectionString;

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapPost("/reserve", async (ReserveStockRequest req, CancellationToken ct) =>
{
    if (req.OrderId <= 0 || string.IsNullOrWhiteSpace(req.Sku) || req.Quantity <= 0)
    {
        return Results.BadRequest(new { error = "orderId (> 0), sku, and quantity (> 0) are required." });
    }

    await using var mysql = new MySqlConnection(mysqlConnString);
    await mysql.OpenAsync(ct);

    await using (var updateCmd = mysql.CreateCommand())
    {
        updateCmd.CommandText = """
            UPDATE inventory
            SET reserved = reserved + @qty
            WHERE sku = @sku AND (on_hand - reserved) >= @qty;
            """;
        updateCmd.Parameters.AddWithValue("@qty", req.Quantity);
        updateCmd.Parameters.AddWithValue("@sku", req.Sku);

        var affected = await updateCmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
        {
            return Results.Conflict(new
            {
                error = $"Insufficient unreserved stock for SKU '{req.Sku}' to reserve {req.Quantity} unit(s).",
                orderId = req.OrderId,
                sku = req.Sku,
                requestedQuantity = req.Quantity,
            });
        }
    }

    var warehouse = string.Empty;
    var onHand = 0;
    var reserved = 0;
    await using (var readCmd = mysql.CreateCommand())
    {
        readCmd.CommandText = "SELECT warehouse, on_hand, reserved FROM inventory WHERE sku = @sku;";
        readCmd.Parameters.AddWithValue("@sku", req.Sku);
        await using var reader = await readCmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            warehouse = reader.GetString(0);
            onHand = reader.GetInt32(1);
            reserved = reader.GetInt32(2);
        }
    }

    await using (var pg = new NpgsqlConnection(pgConnString))
    {
        await pg.OpenAsync(ct);
        await using var pgCmd = pg.CreateCommand();
        pgCmd.CommandText = "UPDATE orders SET status = 'picked' WHERE id = @id;";
        pgCmd.Parameters.AddWithValue("@id", req.OrderId);
        await pgCmd.ExecuteNonQueryAsync(ct);
    }

    return Results.Ok(new
    {
        orderId = req.OrderId,
        sku = req.Sku,
        quantityReserved = req.Quantity,
        warehouse,
        onHand,
        reserved,
        availableAfterReservation = onHand - reserved,
        status = "picked",
    });
});

app.Run();

internal sealed record ReserveStockRequest(int OrderId, string Sku, int Quantity);
