using Catalog.API;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Ordering.API;
using ShopFlow.Messaging;

namespace ShopFlow.Tests;

public sealed class StockServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly CatalogDbContext _db;
    private readonly StockService _sut;
    private readonly Product _keyboard = new() { Name = "Keyboard", Category = "Peripherals", Price = 80m, Stock = 5 };
    private readonly Product _mouse = new() { Name = "Mouse", Category = "Peripherals", Price = 20m, Stock = 1 };

    public StockServiceTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Products.AddRange(_keyboard, _mouse);
        _db.SaveChanges();
        _sut = new StockService(_db);
    }

    [Fact]
    public async Task Reserves_all_lines_and_returns_prices()
    {
        var orderId = Guid.NewGuid();
        var result = await _sut.ReserveAsync(orderId, [new(_keyboard.Id, 2), new(_mouse.Id, 1)]);

        var reserved = Assert.IsType<ReservationResult.Reserved>(result);
        Assert.Equal(80m, reserved.UnitPrices[_keyboard.Id]);
        Assert.Equal(3, _keyboard.Stock);
        Assert.Equal(0, _mouse.Stock);
    }

    [Fact]
    public async Task Rejects_whole_order_when_one_line_is_short_and_takes_nothing()
    {
        var result = await _sut.ReserveAsync(Guid.NewGuid(), [new(_keyboard.Id, 2), new(_mouse.Id, 2)]);

        Assert.IsType<ReservationResult.Rejected>(result);
        Assert.Equal(5, _keyboard.Stock);
        Assert.Equal(1, _mouse.Stock);
    }

    [Fact]
    public async Task Duplicate_lines_for_one_product_are_summed()
    {
        var result = await _sut.ReserveAsync(Guid.NewGuid(), [new(_mouse.Id, 1), new(_mouse.Id, 1)]);
        Assert.IsType<ReservationResult.Rejected>(result);
    }

    [Fact]
    public async Task Unknown_product_is_rejected()
    {
        var result = await _sut.ReserveAsync(Guid.NewGuid(), [new(Guid.NewGuid(), 1)]);
        Assert.IsType<ReservationResult.Rejected>(result);
    }

    [Fact]
    public async Task Redelivered_event_does_not_reserve_twice()
    {
        var orderId = Guid.NewGuid();
        OrderLine[] lines = [new(_keyboard.Id, 2)];

        await _sut.ReserveAsync(orderId, lines);
        var second = await _sut.ReserveAsync(orderId, lines);

        Assert.IsType<ReservationResult.AlreadyProcessed>(second);
        Assert.Equal(3, _keyboard.Stock);
    }

    [Fact]
    public async Task Release_returns_stock_once()
    {
        var orderId = Guid.NewGuid();
        OrderLine[] lines = [new(_keyboard.Id, 2)];
        await _sut.ReserveAsync(orderId, lines);

        Assert.True(await _sut.ReleaseAsync(orderId, lines));
        Assert.False(await _sut.ReleaseAsync(orderId, lines));
        Assert.Equal(5, _keyboard.Stock);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}

public sealed class OrderTests
{
    private static Order NewOrder(Guid productId) => new()
    {
        CustomerEmail = "jane@example.com",
        Items = [new OrderItem { ProductId = productId, Quantity = 3 }]
    };

    [Fact]
    public void Confirm_prices_the_order()
    {
        var productId = Guid.NewGuid();
        var order = NewOrder(productId);

        Assert.True(order.Confirm(new Dictionary<Guid, decimal> { [productId] = 10m }));
        Assert.Equal(OrderStatus.Confirmed, order.Status);
        Assert.Equal(30m, order.Total);
    }

    [Fact]
    public void Late_events_do_not_flip_a_decided_order()
    {
        var order = NewOrder(Guid.NewGuid());
        order.Reject("out of stock");

        Assert.False(order.Confirm(new Dictionary<Guid, decimal>()));
        Assert.Equal(OrderStatus.Rejected, order.Status);
    }

    [Fact]
    public void Rejected_orders_cannot_be_cancelled()
    {
        var order = NewOrder(Guid.NewGuid());
        order.Reject("out of stock");
        Assert.Throws<InvalidOperationException>(order.Cancel);
    }
}
