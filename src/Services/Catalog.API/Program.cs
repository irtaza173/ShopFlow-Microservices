using Catalog.API;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;
using ShopFlow.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddDbContext<CatalogDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Catalog") ?? "Data Source=catalog.db"));
builder.Services.AddScoped<StockService>();

builder.AddRabbitMqEventBus("catalog")
    .Subscribe<OrderPlaced, OrderPlacedHandler>()
    .Subscribe<OrderCancelled, OrderCancelledHandler>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().SeedAsync();

app.UseExceptionHandler();
app.MapOpenApi();
app.MapScalarApiReference(o => o.WithTitle("ShopFlow · Catalog"));
app.MapGet("/health", () => Results.Ok(new { service = "catalog", status = "healthy" }));

var products = app.MapGroup("/api/products").WithTags("Products");

products.MapGet("/", async (CatalogDbContext db, string? category, string? search, int page = 1, int pageSize = 20) =>
{
    pageSize = Math.Clamp(pageSize, 1, 100);
    page = Math.Max(page, 1);

    var query = db.Products.AsNoTracking();
    if (!string.IsNullOrWhiteSpace(category)) query = query.Where(p => p.Category == category);
    if (!string.IsNullOrWhiteSpace(search)) query = query.Where(p => EF.Functions.Like(p.Name, $"%{search}%"));

    var total = await query.CountAsync();
    var items = await query.OrderBy(p => p.Name).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
    return Results.Ok(new { page, pageSize, total, items });
});

products.MapGet("/{id:guid}", async (Guid id, CatalogDbContext db) =>
    await db.Products.FindAsync(id) is { } p ? Results.Ok(p) : Results.NotFound());

products.MapPost("/", async (ProductRequest req, CatalogDbContext db) =>
{
    if (Validate(req) is { } problem) return problem;
    var product = new Product
    {
        Name = req.Name.Trim(), Description = req.Description ?? "", Category = req.Category.Trim(),
        Price = req.Price, Stock = req.Stock
    };
    db.Products.Add(product);
    await db.SaveChangesAsync();
    return Results.Created($"/api/products/{product.Id}", product);
});

products.MapPut("/{id:guid}", async (Guid id, ProductRequest req, CatalogDbContext db) =>
{
    if (Validate(req) is { } problem) return problem;
    if (await db.Products.FindAsync(id) is not { } product) return Results.NotFound();
    product.Name = req.Name.Trim();
    product.Description = req.Description ?? "";
    product.Category = req.Category.Trim();
    product.Price = req.Price;
    product.Stock = req.Stock;
    await db.SaveChangesAsync();
    return Results.Ok(product);
});

products.MapDelete("/{id:guid}", async (Guid id, CatalogDbContext db) =>
    await db.Products.Where(p => p.Id == id).ExecuteDeleteAsync() > 0 ? Results.NoContent() : Results.NotFound());

app.Run();

static IResult? Validate(ProductRequest r)
{
    var errors = new Dictionary<string, string[]>();
    if (string.IsNullOrWhiteSpace(r.Name)) errors["name"] = ["Name is required."];
    if (string.IsNullOrWhiteSpace(r.Category)) errors["category"] = ["Category is required."];
    if (r.Price <= 0) errors["price"] = ["Price must be positive."];
    if (r.Stock < 0) errors["stock"] = ["Stock cannot be negative."];
    return errors.Count > 0 ? Results.ValidationProblem(errors) : null;
}
