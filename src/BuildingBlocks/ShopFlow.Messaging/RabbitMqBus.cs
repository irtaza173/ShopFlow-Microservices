using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ShopFlow.Messaging;

public sealed class RabbitMqOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string Exchange { get; set; } = "shopflow.events";

    /// <summary>Queue name prefix for this service, e.g. "catalog".</summary>
    public required string ServiceName { get; set; }
}

public interface IEventBus
{
    Task PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : IntegrationEvent;
}

public interface IIntegrationEventHandler<in TEvent> where TEvent : IntegrationEvent
{
    Task HandleAsync(TEvent @event, CancellationToken ct);
}

/// <summary>
/// One long-lived connection per service. Events go to a durable topic exchange, routed by event type name.
/// Each subscribed event type gets a durable queue named "{service}.{Event}".
/// </summary>
public sealed class RabbitMqBus(
    IOptions<RabbitMqOptions> options,
    IServiceScopeFactory scopes,
    EventSubscriptions subscriptions,
    ILogger<RabbitMqBus> logger) : BackgroundService, IEventBus
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly RabbitMqOptions _opt = options.Value;
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IConnection? _connection;
    private IChannel? _publishChannel;

    public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : IntegrationEvent
    {
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

        var body = JsonSerializer.SerializeToUtf8Bytes(@event, Json);
        var props = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = @event.EventId.ToString(),
            Type = typeof(TEvent).Name
        };

        await _publishLock.WaitAsync(ct);
        try
        {
            await _publishChannel!.BasicPublishAsync(_opt.Exchange, typeof(TEvent).Name, false, props, body, ct);
        }
        finally
        {
            _publishLock.Release();
        }

        logger.LogInformation("Published {Event} {EventId}", typeof(TEvent).Name, @event.EventId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _connection = await ConnectWithRetryAsync(stoppingToken);
        _publishChannel = await _connection.CreateChannelAsync(cancellationToken: stoppingToken);
        await _publishChannel.ExchangeDeclareAsync(_opt.Exchange, ExchangeType.Topic, durable: true, cancellationToken: stoppingToken);
        _ready.TrySetResult();

        foreach (var (eventType, dispatch) in subscriptions.All)
            await SubscribeAsync(eventType, dispatch, stoppingToken);
    }

    private async Task SubscribeAsync(Type eventType, Func<IServiceProvider, object, CancellationToken, Task> dispatch, CancellationToken ct)
    {
        var channel = await _connection!.CreateChannelAsync(cancellationToken: ct);
        await channel.BasicQosAsync(0, prefetchCount: 10, global: false, ct);

        var queue = $"{_opt.ServiceName}.{eventType.Name}";
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await channel.QueueBindAsync(queue, _opt.Exchange, eventType.Name, cancellationToken: ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            try
            {
                var @event = JsonSerializer.Deserialize(delivery.Body.Span, eventType, Json)
                             ?? throw new InvalidOperationException("Empty message body.");

                await using var scope = scopes.CreateAsyncScope();
                await dispatch(scope.ServiceProvider, @event, ct);
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
            }
            catch (Exception ex)
            {
                // Poison messages are dropped (not requeued) so they can't block the queue forever.
                // A production setup would dead-letter them instead.
                logger.LogError(ex, "Failed handling {Event} from {Queue}", eventType.Name, queue);
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, ct);
            }
        };

        await channel.BasicConsumeAsync(queue, autoAck: false, consumer, ct);
        logger.LogInformation("Subscribed {Queue}", queue);
    }

    private async Task<IConnection> ConnectWithRetryAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = _opt.Host,
            Port = _opt.Port,
            UserName = _opt.User,
            Password = _opt.Password,
            ClientProvidedName = _opt.ServiceName,
            AutomaticRecoveryEnabled = true
        };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await factory.CreateConnectionAsync(ct);
            }
            catch (Exception ex) when (attempt < 30 && !ct.IsCancellationRequested)
            {
                logger.LogWarning("RabbitMQ not reachable at {Host}:{Port} (attempt {Attempt}): {Message}",
                    _opt.Host, _opt.Port, attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        if (_publishChannel is not null) await _publishChannel.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
    }
}

/// <summary>Registry of event type → handler dispatch, built at startup.</summary>
public sealed class EventSubscriptions
{
    private readonly Dictionary<Type, Func<IServiceProvider, object, CancellationToken, Task>> _map = [];

    public IEnumerable<(Type, Func<IServiceProvider, object, CancellationToken, Task>)> All =>
        _map.Select(kv => (kv.Key, kv.Value));

    internal void Add<TEvent>() where TEvent : IntegrationEvent =>
        _map[typeof(TEvent)] = (sp, e, ct) =>
            sp.GetRequiredService<IIntegrationEventHandler<TEvent>>().HandleAsync((TEvent)e, ct);
}

public sealed class EventBusBuilder(IServiceCollection services, EventSubscriptions subscriptions)
{
    public EventBusBuilder Subscribe<TEvent, THandler>()
        where TEvent : IntegrationEvent
        where THandler : class, IIntegrationEventHandler<TEvent>
    {
        services.AddScoped<IIntegrationEventHandler<TEvent>, THandler>();
        subscriptions.Add<TEvent>();
        return this;
    }
}

public static class MessagingExtensions
{
    public static EventBusBuilder AddRabbitMqEventBus(this IHostApplicationBuilder builder, string serviceName)
    {
        builder.Services.AddOptions<RabbitMqOptions>()
            .Bind(builder.Configuration.GetSection("RabbitMq"))
            .Configure(o => o.ServiceName = serviceName);

        var subscriptions = new EventSubscriptions();
        builder.Services.AddSingleton(subscriptions);
        builder.Services.AddSingleton<RabbitMqBus>();
        builder.Services.AddSingleton<IEventBus>(sp => sp.GetRequiredService<RabbitMqBus>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RabbitMqBus>());
        return new EventBusBuilder(builder.Services, subscriptions);
    }
}
