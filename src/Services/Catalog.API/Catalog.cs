using Microsoft.EntityFrameworkCore;
using ShopFlow.Messaging;

namespace Catalog.API;

public sealed class Product
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public string Description { get; set; } = string.Empty;
    public required string Category { get; set; }
    public decimal Price { get; set; }
    public int Stock { get; set; }
}

/// <summary>Remembers which orders already took stock, so redelivered events are idempotent.</summary>
public sealed class Reservation
{
    public Guid OrderId { get; init; }
    public bool Released { get; set; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Reservation> Reservations => Set<Reservation>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Product>(e =>
        {
            e.Property(p => p.Name).HasMaxLength(120);
            e.Property(p => p.Category).HasMaxLength(60);
            e.Property(p => p.Price).HasConversion<double>(); // SQLite has no decimal type
            e.Property(p => p.Stock).IsConcurrencyToken();
            e.HasIndex(p => p.Category);
        });
        b.Entity<Reservation>().HasKey(r => r.OrderId);
    }

    public async Task SeedAsync()
    {
        await Database.EnsureCreatedAsync();
        if (await Products.AnyAsync()) return;

        Products.AddRange(
            new Product { Name = "Mechanical Keyboard", Category = "Peripherals", Price = 89.99m, Stock = 25, Description = "Hot-swappable, RGB, brown switches" },
            new Product { Name = "Wireless Mouse", Category = "Peripherals", Price = 39.50m, Stock = 60, Description = "Ergonomic, 70h battery" },
            new Product { Name = "27\" 4K Monitor", Category = "Displays", Price = 329.00m, Stock = 10, Description = "IPS, USB-C 65W" },
            new Product { Name = "USB-C Dock", Category = "Accessories", Price = 119.00m, Stock = 15, Description = "Dual HDMI, 2.5GbE" },
            new Product { Name = "Noise-Cancelling Headphones", Category = "Audio", Price = 199.00m, Stock = 8, Description = "ANC, 30h playback" },
            new Product { Name = "Webcam 1080p", Category = "Peripherals", Price = 59.00m, Stock = 3, Description = "Auto-focus, dual mics" });
        await SaveChangesAsync();
    }
}

public abstract record ReservationResult
{
    public sealed record Reserved(IReadOnlyDictionary<Guid, decimal> UnitPrices) : ReservationResult;
    public sealed record Rejected(string Reason) : ReservationResult;
    public sealed record AlreadyProcessed : ReservationResult;
}

/// <summary>All-or-nothing stock reservation for an order.</summary>
public sealed class StockService(CatalogDbContext db)
{
    public async Task<ReservationResult> ReserveAsync(Guid orderId, IReadOnlyList<OrderLine> lines, CancellationToken ct = default)
    {
        if (await db.Reservations.AnyAsync(r => r.OrderId == orderId, ct))
            return new ReservationResult.AlreadyProcessed();

        if (lines.Count == 0 || lines.Any(l => l.Quantity <= 0))
            return new ReservationResult.Rejected("Order must contain at least one line with a positive quantity.");

        var wanted = lines.GroupBy(l => l.ProductId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = wanted.Keys.ToList();
        var products = await db.Products.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        foreach (var (id, qty) in wanted)
        {
            if (!products.TryGetValue(id, out var product))
                return new ReservationResult.Rejected($"Product {id} does not exist.");
            if (product.Stock < qty)
                return new ReservationResult.Rejected($"Only {product.Stock} × '{product.Name}' left, {qty} requested.");
        }

        foreach (var (id, qty) in wanted)
            products[id].Stock -= qty;

        db.Reservations.Add(new Reservation { OrderId = orderId });
        await db.SaveChangesAsync(ct); // Stock is a concurrency token: a parallel change makes this throw and the message is retried.

        return new ReservationResult.Reserved(products.ToDictionary(p => p.Key, p => p.Value.Price));
    }

    public async Task<bool> ReleaseAsync(Guid orderId, IReadOnlyList<OrderLine> lines, CancellationToken ct = default)
    {
        var reservation = await db.Reservations.SingleOrDefaultAsync(r => r.OrderId == orderId, ct);
        if (reservation is null || reservation.Released) return false;

        foreach (var line in lines)
        {
            var product = await db.Products.FindAsync([line.ProductId], ct);
            if (product is not null) product.Stock += line.Quantity;
        }

        reservation.Released = true;
        await db.SaveChangesAsync(ct);
        return true;
    }
}

public sealed class OrderPlacedHandler(StockService stock, IEventBus bus, ILogger<OrderPlacedHandler> logger)
    : IIntegrationEventHandler<OrderPlaced>
{
    public async Task HandleAsync(OrderPlaced e, CancellationToken ct)
    {
        switch (await stock.ReserveAsync(e.OrderId, e.Lines, ct))
        {
            case ReservationResult.Reserved r:
                await bus.PublishAsync(new StockReserved(e.OrderId, r.UnitPrices), ct);
                break;
            case ReservationResult.Rejected r:
                await bus.PublishAsync(new StockRejected(e.OrderId, r.Reason), ct);
                break;
            default:
                logger.LogInformation("Order {OrderId} already processed; ignoring duplicate", e.OrderId);
                break;
        }
    }
}

public sealed class OrderCancelledHandler(StockService stock) : IIntegrationEventHandler<OrderCancelled>
{
    public Task HandleAsync(OrderCancelled e, CancellationToken ct) => stock.ReleaseAsync(e.OrderId, e.Lines, ct);
}

public sealed record ProductRequest(string Name, string? Description, string Category, decimal Price, int Stock);
