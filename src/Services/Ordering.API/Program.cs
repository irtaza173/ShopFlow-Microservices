using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Ordering.API;
using Scalar.AspNetCore;
using ShopFlow.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddDbContext<OrderingDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Ordering") ?? "Data Source=ordering.db"));

builder.AddRabbitMqEventBus("ordering")
    .Subscribe<StockReserved, StockReservedHandler>()
    .Subscribe<StockRejected, StockRejectedHandler>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().Database.EnsureCreatedAsync();

app.UseExceptionHandler();
app.MapOpenApi();
app.MapScalarApiReference(o => o.WithTitle("ShopFlow · Ordering"));
app.MapGet("/health", () => Results.Ok(new { service = "ordering", status = "healthy" }));

var orders = app.MapGroup("/api/orders").WithTags("Orders");

// Accepts the order immediately (202) and lets Catalog confirm or reject it asynchronously.
orders.MapPost("/", async (PlaceOrderRequest req, OrderingDbContext db, IEventBus bus, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.CustomerEmail) || req.Lines is not { Count: > 0 } || req.Lines.Any(l => l.Quantity <= 0))
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["order"] = ["A customer email and at least one line with a positive quantity are required."]
        });

    var order = new Order
    {
        CustomerEmail = req.CustomerEmail.Trim(),
        Items = req.Lines.Select(l => new OrderItem { ProductId = l.ProductId, Quantity = l.Quantity }).ToList()
    };
    db.Orders.Add(order);
    await db.SaveChangesAsync(ct);

    await bus.PublishAsync(new OrderPlaced(order.Id, req.Lines), ct);
    return Results.Accepted($"/api/orders/{order.Id}", order);
});

orders.MapGet("/{id:guid}", async (Guid id, OrderingDbContext db) =>
    await db.Orders.FirstOrDefaultAsync(o => o.Id == id) is { } o ? Results.Ok(o) : Results.NotFound());

orders.MapGet("/", async (OrderingDbContext db, string? customerEmail) =>
{
    var query = db.Orders.AsNoTracking();
    if (!string.IsNullOrWhiteSpace(customerEmail)) query = query.Where(o => o.CustomerEmail == customerEmail);
    return Results.Ok(await query.OrderByDescending(o => o.CreatedAtUtc).Take(100).ToListAsync());
});

orders.MapPost("/{id:guid}/cancel", async (Guid id, OrderingDbContext db, IEventBus bus, CancellationToken ct) =>
{
    if (await db.Orders.FirstOrDefaultAsync(o => o.Id == id, ct) is not { } order) return Results.NotFound();

    var wasConfirmed = order.Status == OrderStatus.Confirmed;
    try { order.Cancel(); }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }

    await db.SaveChangesAsync(ct);
    if (wasConfirmed)
        await bus.PublishAsync(new OrderCancelled(order.Id,
            order.Items.Select(i => new OrderLine(i.ProductId, i.Quantity)).ToList()), ct);
    return Results.Ok(order);
});

app.Run();
