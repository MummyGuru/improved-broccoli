using Microsoft.AspNetCore.HttpLogging;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// регистрируем сервис логирования HTTP-запросов
builder.Services.AddHttpLogging(o =>
{
    o.LoggingFields = HttpLoggingFields.RequestPropertiesAndHeaders | HttpLoggingFields.ResponsePropertiesAndHeaders;
});

// логирование каждого HTTP-запроса (пункт 24 задания)
builder.Logging.AddFilter("Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware", LogLevel.Information);

var app = builder.Build();

app.UseHttpLogging();

var validStatuses = new[] { "new", "in_progress", "done" };

// ---------- GET /health ----------
app.MapGet("/health", async (NpgsqlDataSource db, ILogger<Program> logger) =>
{
    try
    {
        await using var cmd = db.CreateCommand("SELECT 1");
        await cmd.ExecuteScalarAsync();
        return Results.Ok(new { status = "healthy", database = "available" });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Health check failed");
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});

// ---------- GET /api/tickets (фильтры, поиск, сортировка, постраничная выдача) ----------
app.MapGet("/api/tickets", async (
    NpgsqlDataSource db,
    string? status,
    int? priority,
    string? q,
    string? sort,
    int page = 1,
    int pageSize = 10) =>
{
    if (status is not null && !validStatuses.Contains(status))
        return Results.BadRequest(new { error = "status must be new, in_progress or done" });

    if (priority is not null && (priority < 1 || priority > 3))
        return Results.BadRequest(new { error = "priority must be between 1 and 3" });

    if (page < 1 || pageSize < 1 || pageSize > 100)
        return Results.BadRequest(new { error = "page must be >= 1, pageSize must be 1..100" });

    var where = new List<string>();
    var p = new Dictionary<string, object>();

    if (status is not null) { where.Add("status = @status"); p["status"] = status; }
    if (priority is not null) { where.Add("priority = @priority"); p["priority"] = priority.Value; }
    if (!string.IsNullOrWhiteSpace(q)) { where.Add("title ILIKE @q"); p["q"] = "%" + q + "%"; }

    var whereSql = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
    var orderSql = sort == "desc" ? " ORDER BY created_at DESC, id DESC" : " ORDER BY created_at ASC, id ASC";

    await using var conn = await db.OpenConnectionAsync();

    long total;
    await using (var countCmd = new NpgsqlCommand("SELECT COUNT(*) FROM tickets" + whereSql, conn))
    {
        foreach (var kv in p) countCmd.Parameters.AddWithValue(kv.Key, kv.Value);
        total = (long)(await countCmd.ExecuteScalarAsync())!;
    }

    var items = new List<Ticket>();
    await using (var cmd = new NpgsqlCommand(
        "SELECT id, title, description, priority, status, created_at FROM tickets"
        + whereSql + orderSql + " LIMIT @limit OFFSET @offset", conn))
    {
        foreach (var kv in p) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
        cmd.Parameters.AddWithValue("limit", pageSize);
        cmd.Parameters.AddWithValue("offset", (page - 1) * pageSize);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(ReadTicket(reader));
    }

    return Results.Ok(new { total, page, pageSize, items });
});

// ---------- GET /api/tickets/{id} ----------
app.MapGet("/api/tickets/{id:int}", async (NpgsqlDataSource db, int id) =>
{
    await using var conn = await db.OpenConnectionAsync();
    await using var cmd = new NpgsqlCommand(
        "SELECT id, title, description, priority, status, created_at FROM tickets WHERE id = @id", conn);
    cmd.Parameters.AddWithValue("id", id);
    await using var r = await cmd.ExecuteReaderAsync();
    if (!await r.ReadAsync())
        return Results.NotFound(new { error = $"ticket {id} not found" });
    return Results.Ok(ReadTicket(r));
});

// ---------- POST /api/tickets ----------
app.MapPost("/api/tickets", async (NpgsqlDataSource db, TicketInput? input) =>
{
    var errors = Validate(input);
    if (errors is not null) return Results.BadRequest(new { errors });

    await using var conn = await db.OpenConnectionAsync();
    await using var cmd = new NpgsqlCommand(@"
        INSERT INTO tickets (title, description, priority, status)
        VALUES (@title, @description, @priority, @status)
        RETURNING id, title, description, priority, status, created_at", conn);
    cmd.Parameters.AddWithValue("title", input!.Title!);
    cmd.Parameters.AddWithValue("description", input.Description!);
    cmd.Parameters.AddWithValue("priority", input.Priority!.Value);
    cmd.Parameters.AddWithValue("status", input.Status ?? "new");
    await using var r = await cmd.ExecuteReaderAsync();
    await r.ReadAsync();
    var ticket = ReadTicket(r);
    return Results.Created($"/api/tickets/{ticket.Id}", ticket);
});

// ---------- PUT /api/tickets/{id} ----------
app.MapPut("/api/tickets/{id:int}", async (NpgsqlDataSource db, int id, TicketInput? input) =>
{
    var errors = Validate(input);
    if (errors is not null) return Results.BadRequest(new { errors });

    await using var conn = await db.OpenConnectionAsync();
    await using var tx = await conn.BeginTransactionAsync();

    string? oldStatus;
    await using (var sel = new NpgsqlCommand("SELECT status FROM tickets WHERE id = @id", conn, tx))
    {
        sel.Parameters.AddWithValue("id", id);
        oldStatus = await sel.ExecuteScalarAsync() as string;
    }
    if (oldStatus is null)
        return Results.NotFound(new { error = $"ticket {id} not found" });

    await using (var upd = new NpgsqlCommand(@"
        UPDATE tickets
        SET title = @title, description = @description,
            priority = @priority, status = @status
        WHERE id = @id", conn, tx))
    {
        upd.Parameters.AddWithValue("title", input!.Title!);
        upd.Parameters.AddWithValue("description", input.Description!);
        upd.Parameters.AddWithValue("priority", input.Priority!.Value);
        upd.Parameters.AddWithValue("status", input.Status ?? oldStatus);
        upd.Parameters.AddWithValue("id", id);
        await upd.ExecuteNonQueryAsync();
    }

    var newStatus = input!.Status ?? oldStatus;
    if (newStatus != oldStatus)
    {
        await using var ev = new NpgsqlCommand(
            "INSERT INTO ticket_events (ticket_id, old_status, new_status) VALUES (@tid, @old, @new)",
            conn, tx);
        ev.Parameters.AddWithValue("tid", id);
        ev.Parameters.AddWithValue("old", oldStatus);
        ev.Parameters.AddWithValue("new", newStatus);
        await ev.ExecuteNonQueryAsync();
    }

    await tx.CommitAsync();

    await using var back = new NpgsqlCommand(
        "SELECT id, title, description, priority, status, created_at FROM tickets WHERE id = @id", conn);
    back.Parameters.AddWithValue("id", id);
    await using var r = await back.ExecuteReaderAsync();
    await r.ReadAsync();
    return Results.Ok(ReadTicket(r));
});

// ---------- DELETE /api/tickets/{id} ----------
app.MapDelete("/api/tickets/{id:int}", async (NpgsqlDataSource db, int id) =>
{
    await using var conn = await db.OpenConnectionAsync();
    await using var cmd = new NpgsqlCommand("DELETE FROM tickets WHERE id = @id", conn);
    cmd.Parameters.AddWithValue("id", id);
    var rows = await cmd.ExecuteNonQueryAsync();
    return rows == 0
        ? Results.NotFound(new { error = $"ticket {id} not found" })
        : Results.NoContent();
});

// ---------- GET /api/stats ----------
app.MapGet("/api/stats", async (NpgsqlDataSource db) =>
{
    await using var conn = await db.OpenConnectionAsync();
    await using var cmd = new NpgsqlCommand("SELECT status, COUNT(*) FROM tickets GROUP BY status", conn);
    var byStatus = new Dictionary<string, long> { ["new"] = 0, ["in_progress"] = 0, ["done"] = 0 };
    long total = 0;
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        var s = r.GetString(0);
        byStatus[s] = r.GetInt64(1);
        total += r.GetInt64(1);
    }
    return Results.Ok(new { total, byStatus });
});

app.Run();

// ---------- вспомогательные функции и модели ----------

static Dictionary<string, string>? Validate(TicketInput? input)
{
    var errors = new Dictionary<string, string>();
    if (input is null)
        return new Dictionary<string, string> { ["body"] = "request body is required" };

    if (string.IsNullOrWhiteSpace(input.Title))
        errors["title"] = "title is required";
    else if (input.Title.Length < 3 || input.Title.Length > 120)
        errors["title"] = "title must be 3-120 characters";

    if (string.IsNullOrWhiteSpace(input.Description))
        errors["description"] = "description is required";

    if (input.Priority is null)
        errors["priority"] = "priority is required";
    else if (input.Priority < 1 || input.Priority > 3)
        errors["priority"] = "priority must be 1-3";

    if (input.Status is not null && input.Status != "new" && input.Status != "in_progress" && input.Status != "done")
        errors["status"] = "status must be new, in_progress or done";

    return errors.Count > 0 ? errors : null;
}

static Ticket ReadTicket(NpgsqlDataReader r) => new(
    r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetDateTime(5));

record Ticket(int Id, string Title, string Description, int Priority, string Status, DateTime CreatedAt);

record TicketInput(string? Title, string? Description, int? Priority, string? Status);
