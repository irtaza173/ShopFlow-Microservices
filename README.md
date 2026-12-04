<div align="center">

# 🛒 ShopFlow Microservices

**Event-driven e-commerce backend: .NET 10 services talking over RabbitMQ behind a YARP gateway**

[![CI](https://github.com/irtaza173/ShopFlow-Microservices/actions/workflows/ci.yml/badge.svg)](https://github.com/irtaza173/ShopFlow-Microservices/actions/workflows/ci.yml)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![RabbitMQ](https://img.shields.io/badge/RabbitMQ-4-FF6600?logo=rabbitmq&logoColor=white)
![YARP](https://img.shields.io/badge/YARP-gateway-0d9488)
![Docker Compose](https://img.shields.io/badge/Docker-Compose-2496ED?logo=docker&logoColor=white)
![License](https://img.shields.io/badge/license-MIT-green)

</div>

Ordering accepts an order right away (`202 Accepted`). Catalog reserves stock **all-or-nothing** and replies with an event, and the order then becomes `Confirmed` or `Rejected`. If a confirmed order is cancelled, the stock goes back. No service calls another directly.

## 🧭 Architecture

```mermaid
flowchart LR
    C[Client] --> G[YARP Gateway :8080]
    G -->|/catalog/*| CAT[Catalog.API]
    G -->|/ordering/*| ORD[Ordering.API]
    ORD -- OrderPlaced / OrderCancelled --> MQ[(RabbitMQ<br/>topic exchange)]
    MQ -- OrderPlaced / OrderCancelled --> CAT
    CAT -- StockReserved / StockRejected --> MQ
    MQ -- StockReserved / StockRejected --> ORD
    CAT --- CDB[(catalog.db)]
    ORD --- ODB[(ordering.db)]
```

```mermaid
sequenceDiagram
    participant C as Client
    participant O as Ordering
    participant MQ as RabbitMQ
    participant K as Catalog
    C->>O: POST /api/orders
    O-->>C: 202 Accepted (Pending)
    O->>MQ: OrderPlaced
    MQ->>K: OrderPlaced
    K->>K: reserve all lines (or none)
    K->>MQ: StockReserved / StockRejected
    MQ->>O: StockReserved / StockRejected
    O->>O: Confirmed (priced) / Rejected
```

## ✨ What it shows

| Concern | How |
|---|---|
| **Database per service** | Catalog and Ordering each own their SQLite DB; no shared tables |
| **Async messaging** | Small hand-written event bus on `RabbitMQ.Client` 7: durable topic exchange, one durable queue per service per event, manual acks, prefetch |
| **Idempotency** | Catalog records a `Reservation` per order, so a redelivered `OrderPlaced` never takes stock twice |
| **Consistency** | Reservation is all-or-nothing; `Stock` is an EF concurrency token; late events can't flip a decided order |
| **Compensation** | Cancelling a confirmed order publishes `OrderCancelled`, and Catalog releases the stock exactly once |
| **Resilience** | Connection retry at startup and automatic recovery; poison messages are nacked, not looped |
| **Gateway** | YARP routes `/catalog/**` and `/ordering/**`, with destinations overridable per environment |
| **Docs** | OpenAPI and Scalar UI on every service (`/scalar/v1`) |
| **CI** | Unit tests, then the **whole stack in Docker Compose**: CI places a real order through the gateway and waits for `Confirmed` |

## 🚀 Run it

```bash
docker compose up --build
```

| URL | What |
|---|---|
| http://localhost:8080/catalog/api/products | Products via the gateway |
| http://localhost:8080/ordering/api/orders | Orders via the gateway |
| http://localhost:15672 | RabbitMQ UI (guest / guest) |

### Try the flow

```bash
PRODUCT=$(curl -s "localhost:8080/catalog/api/products?search=Keyboard" | jq -r '.items[0].id')

ORDER=$(curl -s localhost:8080/ordering/api/orders -H 'content-type: application/json' \
  -d "{\"customerEmail\":\"jane@example.com\",\"lines\":[{\"productId\":\"$PRODUCT\",\"quantity\":2}]}" | jq -r .id)

curl -s localhost:8080/ordering/api/orders/$ORDER | jq '{status,total}'
# → { "status": "Confirmed", "total": 179.98 }

# Ask for more than is in stock → Rejected with a reason
```

### Without Docker

Start RabbitMQ (`docker run -p 5672:5672 rabbitmq:4`), then in three terminals:

```bash
dotnet run --project src/Services/Catalog.API    # :5101
dotnet run --project src/Services/Ordering.API   # :5102
dotnet run --project src/Gateway                 # :5100
```

## 📁 Layout

```
src/
├── BuildingBlocks/ShopFlow.Messaging   → integration events + RabbitMQ event bus
├── Services/Catalog.API                → products, stock reservation, event handlers
├── Services/Ordering.API               → orders, order state machine, event handlers
└── Gateway                             → YARP reverse proxy
tests/ShopFlow.Tests                    → stock + order rules (xUnit, SQLite)
```

## 🧪 Tests

```bash
dotnet test
```

## 📄 License

MIT © Irtaza Nadeem
