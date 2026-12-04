using Microsoft.EntityFrameworkCore;
using ShopFlow.Messaging;

namespace Ordering.API;

public enum OrderStatus { Pending, Confirmed, Rejected, Cancelled }

public sealed class Order
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string CustomerEmail { get; init; }
    public OrderStatus Status { get; private set; } = OrderStatus.Pending;
    public string? RejectionReason { get; private set; }
    public decimal Total { get; private set; }
    public List<OrderItem> Items { get; init; } = [];
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>Applies prices from Catalog and confirms. Returns false if the order already left Pending.</summary>
    public bool Confirm(IReadOnlyDictionary<Guid, decimal> unitPrices)
    {
        if (Status != OrderStatus.Pending) return false;
        foreach (var item in Items)
            item.UnitPrice = unitPrices.GetValueOrDefault(item.ProductId);
        Total = Items.Sum(i => i.UnitPrice * i.Quantity);
        Status = OrderStatus.Confirmed;
        return true;
    }

    public bool Reject(string reason)
    {
        if (Status != OrderStatus.Pending) return false;
        Status = OrderStatus.Rejected;
        RejectionReason = reason;
        return true;
    }

    public void Cancel()
    {
        if (Status is not (OrderStatus.Pending or OrderStatus.Confirmed))
            throw new InvalidOperationException($"A {Status} order cannot be cancelled.");
        Status = OrderStatus.Cancelled;
    }
}

public sealed class OrderItem
{
    public int Id { get; init; }
    public Guid ProductId { get; init; }
    public int Quantity { get; init; }
    public decimal UnitPrice { get; set; }
}

public sealed class OrderingDbContext(DbContextOptions<OrderingDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Order>(e =>
        {
            e.Property(o => o.Status).HasConversion<string>();
            e.Property(o => o.Total).HasConversion<double>();
            e.HasMany(o => o.Items).WithOne().OnDelete(DeleteBehavior.Cascade);
            e.Navigation(o => o.Items).AutoInclude();
        });
        b.Entity<OrderItem>().Property(i => i.UnitPrice).HasConversion<double>();
    }
}

public sealed class StockReservedHandler(OrderingDbContext db, ILogger<StockReservedHandler> logger)
    : IIntegrationEventHandler<StockReserved>
{
    public async Task HandleAsync(StockReserved e, CancellationToken ct)
    {
        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == e.OrderId, ct);
        if (order is null) { logger.LogWarning("StockReserved for unknown order {OrderId}", e.OrderId); return; }
        if (order.Confirm(e.UnitPrices)) await db.SaveChangesAsync(ct);
    }
}

public sealed class StockRejectedHandler(OrderingDbContext db) : IIntegrationEventHandler<StockRejected>
{
    public async Task HandleAsync(StockRejected e, CancellationToken ct)
    {
        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == e.OrderId, ct);
        if (order?.Reject(e.Reason) == true) await db.SaveChangesAsync(ct);
    }
}

public sealed record PlaceOrderRequest(string CustomerEmail, List<OrderLine> Lines);
