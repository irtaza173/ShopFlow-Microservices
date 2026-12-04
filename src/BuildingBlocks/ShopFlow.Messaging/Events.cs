namespace ShopFlow.Messaging;

/// <summary>Base for every message that crosses a service boundary.</summary>
public abstract record IntegrationEvent
{
    public Guid EventId { get; init; } = Guid.NewGuid();
    public DateTime OccurredAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record OrderLine(Guid ProductId, int Quantity);

/// <summary>Ordering → Catalog: please reserve stock for this order.</summary>
public sealed record OrderPlaced(Guid OrderId, IReadOnlyList<OrderLine> Lines) : IntegrationEvent;

/// <summary>Catalog → Ordering: all lines reserved, with the unit prices at reservation time.</summary>
public sealed record StockReserved(Guid OrderId, IReadOnlyDictionary<Guid, decimal> UnitPrices) : IntegrationEvent;

/// <summary>Catalog → Ordering: at least one line could not be reserved; nothing was taken.</summary>
public sealed record StockRejected(Guid OrderId, string Reason) : IntegrationEvent;

/// <summary>Ordering → Catalog: a confirmed order was cancelled; give the stock back.</summary>
public sealed record OrderCancelled(Guid OrderId, IReadOnlyList<OrderLine> Lines) : IntegrationEvent;
