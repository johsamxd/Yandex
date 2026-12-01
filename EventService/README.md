# EventService

Сервис событий: управление событиями (CRUD) и учёт свободных мест. Количество свободных мест уменьшается по сообщению
`BookingConfirmed`, которое приходит из Kafka от [BookingService](../BookingService/README.md). Описание всей системы —
в [корневом README](../README.md), история изменений — в [CHANGELOG.md](CHANGELOG.md).

| | |
|---|---|
| Порт | `5128` (в Docker контейнер слушает `8080`) |
| База данных | PostgreSQL `events` (`events-db`, порт хоста `5434`) |
| Redis | кеш (`StackExchange.Redis`): `event:{id}`, `events:top10` |
| Kafka | подписчик топика `booking-confirmed`, группа `event-service`; создаёт топик при старте |
| Swagger | <http://localhost:5128/swagger> |

## API

| Метод | Endpoint | Доступ | Описание | Ответ |
|---|---|---|---|---|
| GET | `/events` | все | Список с фильтрами (`title`, `from`, `to`) и пагинацией (`page`, `pageSize`) | `200` |
| GET | `/events/top` | все | **Топ-10** событий с наибольшим процентом проданных мест `(total − available) / total`; кеш `events:top10`, TTL 1 мин | `200` |
| GET | `/events/{id}` | все | Событие по id; кеш `event:{id}`, сбрасывается при изменении | `200` / `404` |
| POST | `/events` | **Admin** | Создать событие (`title`, `description`, `startAt`, `endAt`, `totalSeats`) | `201` / `400` / `401` / `403` |
| PUT | `/events/{id}` | **Admin** | Обновить событие | `200` / `400` / `404` / `401` / `403` |
| DELETE | `/events/{id}` | **Admin** | Удалить событие | `204` / `404` / `401` / `403` |

Управление событиями защищено `[Authorize(Roles = "Admin")]`; токен выдаёт UserService. Свободные места напрямую изменить
нельзя: `availableSeats` стартует равным `totalSeats` и уменьшается только обработчиком сообщений из Kafka.

> Эндпоинта бронирования (`POST /events/{id}/book`) в этом сервисе больше нет — бронями занимается BookingService.

## Кеш Redis

`GET /events/{id}` и `GET /events/top` читаются по паттерну Cache-Aside (кеш → база → запись в кеш с TTL).
Событие инвалидируется при `PUT`, `DELETE` и при обработке `BookingConfirmed` (сначала база, потом кеш); топ-10 живёт по TTL.
При недоступности Redis ошибки логируются, а запросы идут в базу. Стратегия, TTL и обоснование — в
[корневом README](../README.md#кеширование-redis).

## Подписка на Kafka

```text
KafkaTopicInitializer ──(создаёт топик, если его нет)──▶ BookingConfirmedConsumer ──▶ BookingConfirmedHandler
   hosted-сервис, стартует первым                      BackgroundService                  Application-слой
```

- `KafkaTopicInitializer` (Infrastructure) через админ-клиент создаёт топик `booking-confirmed` (разделов — `Kafka:TopicPartitions`,
  репликация — `Kafka:TopicReplicationFactor`). `TopicAlreadyExists` — не ошибка; если создать не удалось (10 попыток по 3 с),
  сервис всё равно запускается.
- `BookingConfirmedConsumer` (Infrastructure, `BackgroundService`) подписывается на топик, в цикле читает сообщения и
  десериализует `BookingConfirmed`. Блокирующий `Consume` вынесен в `Task.Run`, чтобы не задерживать старт приложения.
  Так как `BackgroundService` — singleton, а репозитории и `DbContext` — scoped, **на каждое сообщение создаётся отдельный
  scope**.
- `BookingConfirmedHandler` (Application) выполняет бизнес-логику:
  1. повторная бронь (`BookingId` уже есть в `ProcessedBookings`) — пропуск (**идемпотентность**);
  2. событие не найдено — пропуск с `Warning`;
  3. мест не хватает — пропуск с `Warning`;
  4. иначе `AvailableSeats -= Seats` и запись в `ProcessedBookings` — **одним `SaveChanges`**, затем инвалидация кеша `event:{id}`.
- Offset фиксируется вручную **после** успешной обработки (`EnableAutoCommit = false`), группа читает топик с начала
  (`AutoOffsetReset = Earliest`). Некорректный JSON пропускается; при непредвиденной ошибке (например, недоступна БД)
  консьюмер возвращается к тому же сообщению и повторяет через 3 с.

## Данные

| Таблица | Назначение |
|---|---|
| `Events` | События: `Id`, `Title`, `Description`, `StartAt`, `EndAt`, `TotalSeats`, `AvailableSeats`, `CreatedAt` |
| `ProcessedBookings` | Inbox для идемпотентности: `BookingId` (PK), `EventId`, `ProcessedAt` |

Миграции EF Core (`Initial`, `AddProcessedBookings`) лежат в `EventService.Infrastructure/Persistence/Migrations`,
применяются при старте сервиса. Связи с таблицами других сервисов — только по идентификаторам, без внешних ключей.

## Конфигурация

| Ключ | Описание | По умолчанию |
|---|---|---|
| `ConnectionStrings:DefaultConnection` | Подключение к `events` | `Host=localhost;Port=5434;Database=events;...` |
| `Jwt:Secret` / `Issuer` / `Audience` | Параметры проверки JWT — **как в UserService** | см. `appsettings.json` |
| `Redis:ConnectionString` | Подключение к Redis | `localhost:6379` (в Docker — `redis:6379`) |
| `Redis:EventTtlSeconds` | TTL кеша события | `300` |
| `Redis:TopEventsTtlSeconds` | TTL кеша топ-10 | `60` |
| `Kafka:BootstrapServers` | Адрес брокера | `localhost:9092` (в Docker — `kafka:29092`) |
| `Kafka:ConsumerGroup` | Группа потребителей | `event-service` |
| `Kafka:TopicPartitions` | Разделов у создаваемого топика | `3` |
| `Kafka:TopicReplicationFactor` | Фактор репликации топика | `1` |

В Docker переопределяется переменными окружения: `Kafka__BootstrapServers`, `Kafka__ConsumerGroup`, `Redis__ConnectionString`,
`ConnectionStrings__DefaultConnection`, `Jwt__*`.

## Запуск

```bash
# вместе со всей системой
docker compose up --build event-service     # из корня репозитория (поднимет Kafka, Redis и events-db)

# локально (нужны events-db и Kafka: docker compose up -d zookeeper kafka redis events-db)
dotnet run --project EventService/EventService.Presentation
```

## Структура

```text
EventService.Domain          # Event, ProcessedBooking
EventService.Application     # IEventService, ICacheService, CacheKeys, CacheOptions, IBookingConfirmedHandler + BookingConfirmedHandler, абстракции репозиториев
EventService.Infrastructure  # EF Core (AppDbContext, миграции), репозитории, Caching/ (RedisCacheService), Messaging/ (KafkaTopicInitializer, BookingConfirmedConsumer)
EventService.Presentation    # EventController, Program.cs, Swagger
tests/                       # UnitTests (в т. ч. BookingConfirmedHandlerTests), IntegrationTests
Dockerfile                   # многоступенчатая сборка (контекст — корень репозитория)
```

## Тесты

```bash
dotnet test --solution EventService/EventService.slnx
```
