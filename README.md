# Yandex API — сервис управления мероприятиями (микросервисы + Kafka)

Учебный проект для [Яндекс.Практикум](https://practicum.yandex.ru/middle-csharp/).

Монолит из прошлых спринтов разделён на **три независимых микросервиса**, которые обмениваются сообщениями через
**Apache Kafka** и не вызывают друг друга по HTTP. История изменений — в [CHANGELOG.md](CHANGELOG.md).

## Содержание

- [Состав системы](#состав-системы)
- [Архитектура](#архитектура)
- [Поток данных BookingConfirmed](#поток-данных-bookingconfirmed)
- [Запуск](#запуск)
- [Проверка сценария целиком](#проверка-сценария-целиком)
- [Кеширование (Redis)](#кеширование-redis)
- [Наблюдаемость](#наблюдаемость-opentelemetry-prometheus-jaeger-grafana)
- [JWT и роли](#jwt-и-роли)
- [Конфигурация](#конфигурация)
- [Тесты](#тесты)
- [Структура репозитория](#структура-репозитория)
- [Известные ограничения](#известные-ограничения)

## Состав системы

| Компонент | Назначение | Порт на хосте | База данных |
|---|---|---|---|
| [**UserService**](UserService/README.md) | Регистрация, вход, выдача JWT | `5129` | `users-db` (PostgreSQL, `5433`) |
| [**EventService**](EventService/README.md) | CRUD событий, топ-10, учёт свободных мест, подписка на Kafka, кеш в Redis | `5128` | `events-db` (PostgreSQL, `5434`) |
| [**BookingService**](BookingService/README.md) | Создание и отмена броней, публикация в Kafka | `5130` | `bookings-db` (PostgreSQL, `5435`) |
| [**Shared**](Shared/) | Общий код: базовые типы, DTO, middleware, `Shared.Contracts` (контракт события и имя топика) | — | — |
| Prometheus | Метрики всех сервисов (`/metrics`) | `9090` | — |
| Jaeger | Трейсы (HTTP + SQL), OTLP gRPC | UI `16686`, OTLP `4317` | — |
| Grafana | Дашборд latency / throughput / error rate | `3000` (`admin` / `admin`) | том `grafana-data` |
| Redis | Кеш сервиса Events (`event:{id}`, `events:top10`) | только внутри сети Docker (`redis:6379`) | — |
| Kafka + Zookeeper | Брокер сообщений | `9092` (с хоста), `kafka:29092` (внутри Docker) | — |

Swagger каждого сервиса: `http://localhost:<порт>/swagger` (в Docker сервисы стартуют в окружении `Development`).

У каждого сервиса **своя база и свой контекст EF Core со своей миграцией**. Внешних ключей между базами нет — сервисы
связаны только идентификаторами (`UserId`, `EventId`, `BookingId`).

## Архитектура

Каждый сервис построен по принципам чистой архитектуры: `Domain ← Application ← Infrastructure ← Presentation`
(зависимости направлены внутрь). Общий код лежит в `Shared`.

```mermaid
flowchart LR
    Client([Клиент])

    subgraph Users[UserService]
        U[Auth API]
    end
    subgraph Events[EventService]
        E[Events API]
        C[BookingConfirmedConsumer]
    end
    subgraph Bookings[BookingService]
        B[Bookings API]
        BG[BookingBackgroundService]
        P[KafkaBookingEventPublisher]
    end

    R[(Redis)]
    UDB[(users-db)]
    EDB[(events-db)]
    BDB[(bookings-db)]
    K{{"Kafka<br/>topic: booking-confirmed"}}

    Client -->|POST /auth/login → JWT| U
    Client -->|JWT| E
    Client -->|JWT| B
    U --- UDB
    E --- EDB
    E -. кеш .- R
    B --- BDB
    B --> BG --> P -->|BookingConfirmed| K
    K -->|BookingConfirmed| C --> E
```

Принципы:

- **Никаких синхронных вызовов между сервисами.** Bookings ничего не знает про устройство Events.
- **Согласованность в конечном счёте (eventual consistency).** Места у события уменьшаются не мгновенно, а после
  обработки сообщения из Kafka.
- **Общий JWT.** Токен выдаёт только UserService; EventService и BookingService проверяют его по общим
  секрету, издателю и аудитории.

## Поток данных BookingConfirmed

| Шаг | Кто | Что происходит |
|---|---|---|
| 1 | Клиент → **Bookings** | `POST /bookings` создаёт бронь в статусе `Pending` (`202 Accepted`) |
| 2 | **Bookings** (`BookingBackgroundService`) | Каждые 5 с берёт `Pending`-брони, подтверждает бронь (`Confirmed`) и **сохраняет статус в свою БД** |
| 3 | **Bookings** (`KafkaBookingEventPublisher`) | **Только после сохранения** публикует `BookingConfirmed` в топик `booking-confirmed`. Ключ сообщения — `EventId` |
| 4 | **Kafka** | Сообщения с одним ключом попадают в один раздел и читаются по порядку — брони одного события обрабатываются последовательно |
| 5 | **Events** (`BookingConfirmedConsumer`) | Подписан на топик (группа `event-service`), десериализует сообщение, на каждое сообщение создаёт отдельный scope |
| 6 | **Events** (`BookingConfirmedHandler`) | Если бронь ещё не обработана — уменьшает `AvailableSeats` и записывает `BookingId` в таблицу `ProcessedBookings` (одной транзакцией) |
| 7 | **Events** | Только после успешной обработки фиксирует offset в Kafka |

Крайние случаи обработчик **пропускает с логированием** (подписчик не падает на «плохом» сообщении):

| Ситуация | Поведение |
|---|---|
| Событие не найдено | `Warning` в лог, сообщение пропущено |
| Нет свободных мест | `Warning` в лог, места не меняются |
| Повторная доставка той же брони | Пропуск: места второй раз **не** уменьшаются (идемпотентность по `BookingId`) |
| Некорректный JSON | `Error` в лог, сообщение пропущено |
| Временная ошибка (например, БД недоступна) | Подписчик возвращается к этому сообщению и повторяет через 3 с |

### Контракт события

Лежит в отдельном проекте [`Shared/Shared.Contracts`](Shared/Shared.Contracts), который подключают и издатель, и подписчик:

```csharp
public static class KafkaTopics
{
    public const string BookingConfirmed = "booking-confirmed";
}

public sealed record BookingConfirmed(
    Guid BookingId,      // идентификатор брони
    Guid EventId,        // событие, у которого уменьшаются места
    Guid UserId,         // пользователь, создавший бронь
    int Seats,           // сколько мест занимает бронь
    DateTime ConfirmedAt // момент подтверждения (UTC)
);
```

Пример сообщения в топике (JSON, camelCase):

```json
{
  "bookingId": "7a8b9c0d-1e2f-3a4b-5c6d-7e8f9a0b1c2d",
  "eventId": "3f8c9a2b-1d4e-5f6a-7b8c-9d0e1f2a3b4c",
  "userId": "0b1c2d3e-4f5a-6b7c-8d9e-0f1a2b3c4d5e",
  "seats": 1,
  "confirmedAt": "2026-11-25T10:00:00Z"
}
```

### Топик

Топик `booking-confirmed` создаёт **EventService** при старте (`KafkaTopicInitializer`, hosted-сервис, который
регистрируется раньше подписчика): 3 раздела, фактор репликации 1. Если топик уже существует — создание пропускается; если
создать не удалось — сервис всё равно запускается (после 10 попыток с паузой 3 с). Автосоздание топиков на брокере в
`docker-compose.yml` отключено, поэтому система работает «из коробки» даже на пустом брокере.

## Запуск

### В Docker (одной командой)

Требуется Docker с Docker Compose.

```bash
git clone https://github.com/johsamxd/Yandex.git
cd Yandex
docker compose up --build
```

Поднимутся Zookeeper, Kafka, Redis, три базы PostgreSQL, три сервиса и стек наблюдаемости (Prometheus, Jaeger, Grafana) (миграции применяются автоматически при старте).
Когда в логах появится `Subscribed to booking-confirmed`, система готова:

- Grafana — <http://localhost:3000> (`admin` / `admin`), Prometheus — <http://localhost:9090>, Jaeger — <http://localhost:16686>
- UserService — <http://localhost:5129/swagger>
- EventService — <http://localhost:5128/swagger>
- BookingService — <http://localhost:5130/swagger>

Остановка: `docker compose down` (с удалением данных баз: `docker compose down -v`).

### Локально (сервисы через `dotnet run`, инфраструктура в Docker)

```bash
# только Kafka, Zookeeper, Redis и базы
docker compose up -d zookeeper kafka redis users-db events-db bookings-db

dotnet run --project UserService/UserService.Presentation
dotnet run --project EventService/EventService.Presentation
dotnet run --project BookingService/BookingService.Presentation
```

Строки подключения и адрес Kafka по умолчанию (`localhost:9092`, порты баз `5433/5434/5435`) уже прописаны в
`appsettings.json` каждого сервиса.

### Сборка

```bash
dotnet build Yandex.slnx
```

## Проверка сценария целиком

Удобнее всего в Swagger (кнопка **Authorize**); ниже — то же через `curl`.

**1. Получить токен администратора (UserService)**

Первый администратор создаётся сидом при старте UserService (`AdminSeed`, в Docker по умолчанию `admin` / `admin123`).
Обычный пользователь регистрируется через `POST /auth/register`; роль `Admin` при самостоятельной регистрации запрещена (`403`).

```bash
curl -X POST http://localhost:5129/auth/login -H "Content-Type: application/json" \
  -d '{"login":"admin","password":"admin123"}'
# в ответе — token; дальше он подставляется как TOKEN
```

**2. Создать событие (EventService, роль Admin) и запомнить `totalSeats`**

```bash
curl -X POST http://localhost:5128/events -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"title":"Конференция по C#","description":"Ежегодная конференция","startAt":"2026-12-01T10:00:00Z","endAt":"2026-12-01T18:00:00Z","totalSeats":10}'
# в ответе — id события (EVENT_ID), availableSeats = 10
```

**3. Создать бронь (BookingService)**

```bash
curl -X POST http://localhost:5130/bookings -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d "{\"eventId\":\"$EVENT_ID\"}"
# 202 Accepted, status = Pending; дождитесь ~5–10 секунд, пока бронь станет Confirmed
curl http://localhost:5130/bookings/$BOOKING_ID -H "Authorization: Bearer $TOKEN"
```

**4. Убедиться, что места уменьшились (EventService)**

```bash
curl http://localhost:5128/events/$EVENT_ID
# availableSeats = 9 — событие прошло через Kafka
```

Как убедиться, что обмен идёт именно через Kafka, а не по HTTP:

- в логах `booking-service` — `BookingConfirmed for booking … published to booking-confirmed [partition …, offset …]`;
- в логах `event-service` — `Reserved 1 seat(s) for event … (booking …)`;
- в коде нет ни одного HTTP-клиента: `BookingService` не ссылается на `EventService` и наоборот — их связывает только
  `Shared.Contracts`.

Посмотреть сообщения в топике:

```bash
docker exec -it eventapi-kafka kafka-console-consumer --bootstrap-server localhost:29092 \
  --topic booking-confirmed --from-beginning --property print.key=true
```

## Кеширование (Redis)

EventService кеширует чтение в Redis по паттерну **Cache-Aside**: сначала кеш, при промахе — база и запись результата в кеш с TTL.
Абстракция `ICacheService` (Get / Set с TTL / Remove) определена в Application, реализация `RedisCacheService` на
`StackExchange.Redis` — в Infrastructure. Клиент Redis (`IConnectionMultiplexer`) — потокобезопасный и тяжёлый, поэтому
зарегистрирован в DI **как singleton**. Все ключи собраны в одном месте — `CacheKeys`.

| Что | Ключ | TTL (конфигурация) | Как актуализируется |
|---|---|---|---|
| Событие по id — `GET /events/{id}` | `event:{id}` | 5 мин (`Redis:EventTtlSeconds`) | **Инвалидация при записи** + TTL как страховка |
| Топ-10 — `GET /events/top` | `events:top10` | 1 мин (`Redis:TopEventsTtlSeconds`) | **Только по TTL** |

`GET /events/top` (без авторизации) возвращает 10 событий с наибольшим процентом проданных мест:
`(total_seats - available_seats) / total_seats`. События с `total_seats = 0` пропускаются, при равенстве порядок
определяют дата начала и id. Запрос выполняется одним SQL с сортировкой на стороне PostgreSQL.

### Стратегия для события: инвалидация при записи

При `PUT /events/{id}`, `DELETE /events/{id}` и при обработке `BookingConfirmed` из Kafka ключ `event:{id}` **удаляется**;
следующий читающий запрос идёт в базу и прогревает кеш свежими данными. Почему не «обновление при записи»:

- **Меньше дублирования и ошибок.** Запись в кеш потребовала бы в каждом месте записи собирать актуальный `EventDto`;
  удалить ключ достаточно знать только `id`. Это особенно важно для Kafka-обработчика, который меняет всего одно поле.
- **Нет гонки «последняя запись победила».** Если два писателя одновременно обновляют кеш, в нём может остаться
  старое значение. Удаление безопасно: худший исход — лишний промах.
- **Удаление события** — это просто удаление ключа, отдельной логики не нужно.
- Событие читают гораздо чаще, чем меняют, поэтому цена одного промаха после записи ничтожна.

**Порядок операций: сначала база, потом кеш.** Сервис сохраняет изменения (`SaveChanges`) и только затем удаляет ключ.
Если выполнение оборвётся между шагами, база останется актуальной, а кеш устареет не дольше, чем на TTL. Обратный порядок
опасен: после удаления ключа, но до записи в базу, читатель успел бы прогреть кеш **старым** значением.

Дополнительно:

- **Создание события** кеш не трогает: ключа `event:{id}` ещё нет, а ответ «не найдено» не кешируется
  (иначе созданное позже событие «не нашлось» бы до конца TTL).
- **Асинхронные изменения.** `BookingConfirmedHandler` (подписчик Kafka) уменьшает `available_seats`, поэтому после
  `SaveChanges` он инвалидирует `event:{id}` — без этого `GET /events/{id}` показывал бы устаревшее число мест до конца TTL.
  Обработчик пропускает дубликаты и «плохие» сообщения *до* изменения данных, поэтому кеш сбрасывается только при реальном изменении.
- **Топ-10 не инвалидируется** ни при записи, ни при бронировании: это рейтинговый агрегат, небольшое устаревание
  некритично, а инвалидация при каждой брони сводила бы кеш на нет и нагружала базу в самый популярный момент.

### Выбор TTL

- **`events:top10` — 60 секунд.** Это самый горячий запрос (главная страница, без авторизации). При любой нагрузке в базу
  уходит не больше одного запроса в минуту, а рейтинг за минуту почти не меняется.
- **`event:{id}` — 300 секунд.** Актуальность обеспечивает инвалидация, а TTL — страховка на случай, если инвалидация не
  сработала (Redis был недоступен в момент записи). Это верхняя граница устаревания; она же освобождает память от
  событий, которые давно никто не читает.

Оба значения и строка подключения вынесены в конфигурацию (секция `Redis`) и переопределяются переменными окружения.

### Поведение при недоступности Redis

Кеш — оптимизация, а не источник истины, поэтому сервис **деградирует без ошибки для клиента**:

- клиент создаётся с `AbortOnConnectFail = false`: приложение стартует и без Redis, а подключение восстанавливается в фоне;
- `RedisCacheService` перехватывает **любую** ошибку, логирует её на уровне `Warning` и не пробрасывает: чтение
  превращается в промах (запрос идёт в базу), запись и удаление пропускаются; повреждённый JSON тоже считается промахом;
- пока соединение разорвано, обращения к Redis не выполняются вовсе (быстрый отказ), таймауты короткие (1–2 с);
- если Redis был недоступен в момент записи и ключ не удалось инвалидировать, устаревшая запись живёт не дольше TTL (5 минут) —
  осознанный компромисс в пользу доступности.

### Ограничения

- Классическая гонка Cache-Aside: читатель может прочитать старые данные из базы, а записать их в кеш уже *после*
  инвалидации. Окно очень узкое, а устаревание ограничено TTL.
- Нет защиты от «лавины» (cache stampede): когда ключ `events:top10` истекает, несколько параллельных запросов могут одновременно пойти в базу.
- Не кешируется список `GET /events` (комбинаций фильтров и страниц слишком много).
- Redis развёрнут в одном экземпляре без персистентности: после перезапуска кеш просто прогревается заново.

### Как проверить

```bash
docker compose up --build

curl http://localhost:5128/events/top                          # промах → база → кеш
docker exec -it eventapi-redis redis-cli keys '*'              # events:top10, event:<id>
docker exec -it eventapi-redis redis-cli ttl events:top10      # сколько секунд осталось

curl http://localhost:5128/events/$EVENT_ID                    # первый запрос — промах, дальше — из кеша
docker exec -it eventapi-redis redis-cli get event:$EVENT_ID

# изменили событие → ключ удалён (PUT с токеном админа)
docker exec -it eventapi-redis redis-cli exists event:$EVENT_ID   # 0

# работа без Redis: запросы продолжают работать, в логах event-service — Warning
docker compose stop redis
curl http://localhost:5128/events/top                          # 200 OK
```

## Наблюдаемость (OpenTelemetry, Prometheus, Jaeger, Grafana)

Все три сервиса отдают телеметрию трёх видов: **метрики**, **трейсы** и **структурированные логи**.

| Инструмент | Зачем | Где настроен |
|---|---|---|
| **OpenTelemetry SDK** | Единый способ собрать метрики и трейсы: автоинструментация ASP.NET Core (входящие HTTP), `HttpClient` (исходящие HTTP), EF Core (SQL-запросы) и метрики рантайма .NET | `Program.cs` каждого сервиса (`AddOpenTelemetry()`) |
| **Prometheus** | Хранит метрики; раз в 15 с опрашивает `/metrics` каждого сервиса | [`prometheus.yml`](prometheus.yml) |
| **Jaeger** | Хранит и показывает трейсы (цепочка спанов: HTTP-запрос → SQL-запросы). Сервисы отправляют их по OTLP gRPC | `Otlp:Endpoint` |
| **Grafana** | Дашборд: latency, throughput, error rate, рантайм .NET. Источник данных и дашборд подключаются автоматически | [`grafana/`](grafana) |
| **Serilog** (`CompactJsonFormatter`) | Логи — одна строка = один JSON-объект | `Program.cs`, секция `Serilog` |

```mermaid
flowchart LR
    subgraph Apps[Сервисы]
        U[user-service]
        E[event-service]
        B[booking-service]
    end
    P[(Prometheus)]
    J[Jaeger]
    G[Grafana]

    P -->|"scrape GET /metrics, каждые 15 с"| U
    P --> E
    P --> B
    U -->|"OTLP gRPC :4317 (трейсы)"| J
    E --> J
    B --> J
    G -->|PromQL| P
    Apps -->|"JSON-логи в stdout"| L[(docker compose logs)]
```

### Адреса

| Компонент | Адрес | Примечание |
|---|---|---|
| **Prometheus** | <http://localhost:9090> | Status → Targets — состояние сбора метрик |
| **Jaeger UI** | <http://localhost:16686> | в поле *Service* выберите сервис |
| **Grafana** | <http://localhost:3000> | логин `admin`, пароль `admin` (только для учебного стенда) |
| Метрики сервисов | <http://localhost:5129/metrics> (users), <http://localhost:5128/metrics> (events), <http://localhost:5130/metrics> (bookings) | формат Prometheus |
| OTLP gRPC (приём трейсов) | `localhost:4317` (внутри Docker — `jaeger:4317`) | |

Имена сервисов (ресурс OpenTelemetry `service.name`, они же видны в Jaeger): `user-service`, `event-service`, `booking-service`.
В Prometheus метки `job` совпадают с именами сервисов в `docker-compose.yml`.

### Запуск стека

```bash
docker compose up --build
```

Одной командой поднимается и приложение, и мониторинг (Prometheus, Jaeger, Grafana). Только мониторинг:
`docker compose up -d prometheus jaeger grafana`. Если сервисы запускаются локально через `dotnet run`, а не в Docker,
Prometheus в контейнере до них не достучится по `*-service:8080` — для локального режима используйте полный `docker compose up`.

### Как проверить

1. **Метрики сервисов.** Откройте `http://localhost:5128/metrics` (и `5129`, `5130`) — в ответе строки вида
   `http_server_request_duration_seconds_bucket{...}`.
2. **Prometheus.** Status → Targets: все три цели `user-service`, `event-service`, `booking-service` в состоянии **UP**.
3. **Нагрузка** (метрик и трейсов нет, пока нет запросов):

   ```bash
   # bash
   for i in $(seq 1 200); do curl -s -o /dev/null http://localhost:5128/events/top; done
   ```

   ```powershell
   # PowerShell
   1..200 | ForEach-Object { curl.exe -s -o NUL http://localhost:5128/events/top }
   ```

   Чтобы увидеть 4xx/5xx, добавьте запросы к несуществующим данным: `curl -i http://localhost:5128/events/00000000-0000-0000-0000-000000000001` (404).
   Чтобы в дашборде появились все сервисы, пройдите [сценарий проверки](#проверка-сценария-целиком): вход, создание события, бронь.
4. **Jaeger.** <http://localhost:16686> → *Service* = `event-service` → *Find Traces*. В трейсе `GET events/{id:guid}` видны спан входящего HTTP-запроса
   и вложенные спаны SQL-запросов к PostgreSQL (EF Core). Аналогично для `user-service` (`POST auth/login`) и `booking-service` (`POST bookings`).
5. **Grafana.** <http://localhost:3000> → Dashboards → папка **EventAPI** → **EventAPI — Services Overview**.
6. **Логи.** `docker compose logs event-service` — каждая строка является JSON-объектом.

### Метрики

Все метрики HTTP собирает автоинструментация ASP.NET Core (экспортёр Prometheus переводит точки в подчёркивания и добавляет единицу измерения):

| Метрика | Что показывает | Для чего |
|---|---|---|
| `http_server_request_duration_seconds_bucket` / `_sum` / `_count` | Гистограмма длительности запросов | **Latency** (`histogram_quantile`), **throughput** (`rate(..._count)`), **error rate** (по метке `http_response_status_code`) |
| `http_server_active_requests` | Запросы, обрабатываемые прямо сейчас | Нагрузка, «застрявшие» запросы |
| `dotnet_gc_collections_total`, `dotnet_process_memory_working_set_bytes`, `dotnet_thread_pool_thread_count` и др. | Рантайм .NET: сборки мусора, память, пул потоков | Утечки памяти, исчерпание потоков |

Полезные метки: `job` (сервис), `http_route` (шаблон маршрута, например `events/{id:guid}`), `http_request_method`, `http_response_status_code`.
Имена runtime-метрик зависят от версии пакета `OpenTelemetry.Instrumentation.Runtime`: в старых версиях они начинаются с `process_runtime_dotnet_...`.
Дашборд использует оба варианта; если панели рантайма пусты, найдите нужное имя на `/metrics` и поправьте запрос.

### Дашборд Grafana

Дашборд [`grafana/dashboards/eventapi-overview.json`](grafana/dashboards/eventapi-overview.json) создаётся автоматически
(**provisioning**: источник данных `Prometheus` и сам дашборд лежат в репозитории, вручную ничего настраивать не нужно).
Вверху — переменная **Сервис** (можно выбрать один или несколько).

| Блок | Панели | Запрос (суть) |
|---|---|---|
| Обзор | Throughput, Error rate (5xx), Latency p95, Active requests | `sum(rate(http_server_request_duration_seconds_count[..]))`; доля 5xx; `histogram_quantile(0.95, ...)`; `sum(http_server_active_requests)` |
| Throughput и нагрузка | req/s по сервисам, Active requests по сервисам | `sum by (job) (rate(..._count[..]))`, `sum by (job) (http_server_active_requests)` |
| Latency | p50 / p95 / p99; p95 по сервисам | `histogram_quantile(0.5 / 0.95 / 0.99, sum by (le) (rate(..._bucket[..])))` |
| Ошибки | Error rate по сервисам; запросы по кодам ответа | отношение `rate(..._count{http_response_status_code=~"5.."})` к общему `rate(..._count)` |
| Эндпоинты | Throughput и latency p95 по `http_route` | `sum by (job, http_route) (...)` |
| Рантайм .NET | GC, память, потоки пула | `dotnet_gc_collections_total`, `dotnet_process_memory_working_set_bytes`, `dotnet_thread_pool_thread_count` |

Определения: **throughput** — число запросов в секунду; **latency** — перцентили длительности запроса (p95 = 95 % запросов быстрее этого значения);
**error rate** — доля ответов с кодом 5xx (ответы 4xx — ошибки клиента, в error rate не входят).
Даже без пользовательского трафика графики не пустые: Prometheus каждые 15 с сам обращается к `/metrics`, и эти запросы тоже попадают в метрики.

**Как изменить дашборд.** Правьте панели в интерфейсе (provisioning разрешает сохранение: `allowUiUpdates: true`), затем
*Dashboard → Share → Export → Export for sharing externally → Save to file* и замените `grafana/dashboards/eventapi-overview.json` (Grafana подхватывает файл раз в 30 с).

**Как создать дашборд вручную** (без provisioning): *Connections → Data sources → Add → Prometheus*, URL `http://prometheus:9090`;
*Dashboards → New → New dashboard → Add visualization*, затем запросы:

| Панель | Запрос PromQL |
|---|---|
| Latency p95 (также 0.5 и 0.99) | `histogram_quantile(0.95, sum by (le, job) (rate(http_server_request_duration_seconds_bucket[$__rate_interval])))` |
| Active requests | `sum by (job) (http_server_active_requests)` |
| Throughput (RPS) | `sum by (job) (rate(http_server_request_duration_seconds_count[$__rate_interval]))` |
| Error rate | `sum by (job) (rate(http_server_request_duration_seconds_count{http_response_status_code=~"5.."}[$__rate_interval])) / sum by (job) (rate(http_server_request_duration_seconds_count[$__rate_interval]))` |

### Структурированные логи

Serilog пишет в консоль в формате `CompactJsonFormatter`: каждая строка — отдельный JSON-объект, поэтому логи легко собирать и фильтровать.

```json
{"@t":"2026-12-01T09:00:00.1234567Z","@mt":"Reserved {Seats} seat(s) for event {EventId} (booking {BookingId}); {Available} left","Seats":1,"EventId":"3f8c9a2b-...","BookingId":"7a8b9c0d-...","Available":9,"SourceContext":"EventService.Application.Services.BookingConfirmedHandler"}
```

| Поле | Значение |
|---|---|
| `@t` | время события (UTC) |
| `@mt` | шаблон сообщения (значения параметров лежат в отдельных полях — `Seats`, `EventId`, …) |
| `@l` | уровень; для `Information` поле опускается |
| `@x` | текст исключения (если есть) |
| `SourceContext` | источник — класс, который записал сообщение |

Уровни настраиваются секцией `Serilog:MinimumLevel` (по умолчанию `Information`, для `Microsoft` и `System` — `Warning`). Пример разбора:
`docker compose logs --no-log-prefix event-service | jq 'select(.["@l"] == "Warning")'`.

### Конфигурация

| Ключ | Описание | По умолчанию (в Docker) |
|---|---|---|
| `Otlp:Endpoint` | Адрес OTLP-приёмника трейсов (Jaeger) | `http://localhost:4317` (`http://jaeger:4317`, переменная `Otlp__Endpoint`) |
| `Serilog:MinimumLevel:Default` | Минимальный уровень логов | `Information` |
| `Serilog:MinimumLevel:Override:Microsoft` / `System` | Уровни для библиотечных пространств имён | `Warning` |

### Ограничения

- Контекст трассировки **не передаётся через Kafka**: путь «бронь подтверждена → места уменьшились» виден как два отдельных трейса (в `booking-service` и в `event-service`).
- Логи только в `stdout` контейнеров: централизованного сбора (Loki, ELK) нет.
- Prometheus и Jaeger (all-in-one) хранят данные в памяти/контейнере — после пересоздания контейнеров история теряется; Grafana хранит настройки в томе `grafana-data`.
- Пароль Grafana `admin / admin` — только для учебного стенда.

## JWT и роли

Токен выдаёт **только UserService** (`POST /auth/login`). EventService и BookingService проверяют тот же токен, поэтому
во всех трёх сервисах совпадают параметры секции `Jwt`: `Secret`, `Issuer`, `Audience`.
В Docker они задаются в одном месте — в блоке `x-jwt-env` файла `docker-compose.yml` (переопределяются переменными
`JWT_SECRET`, `JWT_ISSUER`, `JWT_AUDIENCE`).

| Роль | Права |
|---|---|
| **Анонимный** | `GET /events`, `GET /events/{id}`, `POST /auth/register`, `POST /auth/login` |
| **User** | Всё, что анонимный, плюс `POST /bookings`, `GET /bookings/{id}` и `DELETE /bookings/{id}` — только свои брони |
| **Admin** | Всё, что User, плюс `POST/PUT/DELETE /events` и доступ к чужим броням |

| Ситуация | Ответ |
|---|---|
| Эндпоинты броней без токена | `401 Unauthorized` |
| `POST/PUT/DELETE /events` без токена | `401 Unauthorized` |
| `POST/PUT/DELETE /events` с токеном роли `User` | `403 Forbidden` |

Роль `Admin` выдаётся только сидом (`AdminSeed`) или существующим администратором (`POST /auth/register` с токеном админа и `"role":"Admin"`).

Роль лежит в claim `ClaimTypes.Role`, идентификатор пользователя — в `ClaimTypes.NameIdentifier`; сервисы читают их из
токена и не обращаются в UserService.

> **Секрет и пароль админа в `appsettings.json` / `docker-compose.yml` — только для учебного стенда.** В реальной среде используйте user-secrets,
> переменные окружения (`Jwt__Secret`) или хранилище секретов. Секрет должен быть не короче 32 символов.

## Конфигурация

Любое значение из `appsettings.json` переопределяется переменной окружения (`__` — разделитель вложенных ключей).

| Параметр | Сервисы | Описание | Пример в Docker |
|---|---|---|---|
| `ConnectionStrings__DefaultConnection` | все | Строка подключения к **своей** базе | `Host=events-db;Port=5432;Database=events;...` |
| `Jwt__Secret`, `Jwt__Issuer`, `Jwt__Audience` | все | Общие параметры JWT | см. `x-jwt-env` |
| `AdminSeed__Login`, `AdminSeed__Password` | Users | Первый администратор (создаётся при старте, если его нет) | `admin` / `admin123` (`ADMIN_LOGIN`, `ADMIN_PASSWORD`) |
| `Redis__ConnectionString` | Events | Подключение к Redis | `redis:6379` |
| `Redis__EventTtlSeconds` / `Redis__TopEventsTtlSeconds` | Events | TTL кеша события и топ-10 | `300` / `60` |
| `Otlp__Endpoint` | все | OTLP-приёмник трейсов (Jaeger) | `http://jaeger:4317` |
| `Kafka__BootstrapServers` | Events, Bookings | Адрес брокера | `kafka:29092` |
| `Kafka__ConsumerGroup` | Events | Группа потребителей | `event-service` |
| `Kafka__TopicPartitions` / `Kafka__TopicReplicationFactor` | Events | Параметры создаваемого топика | `3` / `1` |
| `BookingBackground__PollingIntervalSeconds` / `ProcessingDelaySeconds` | Bookings | Интервал опроса `Pending`-броней и имитация внешней обработки | `5` / `2` |

Группа потребителей определяет, как сообщения делятся между экземплярами: внутри одной группы каждое сообщение получает
только один экземпляр, поэтому при масштабировании EventService места не уменьшатся дважды. Другим сервисам, которые
захотят читать этот же топик, нужна **своя** группа.

## Тесты

```bash
dotnet test --solution Yandex.slnx
```

- **Юнит-тесты** (`*.UnitTests`) используют InMemory-провайдер EF Core и не требуют внешних сервисов (Redis и Kafka в них
  подменены заглушками). В EventService отдельно покрыто кеширование: попадание, промах, инвалидация и порядок «сначала база, потом кеш»:
  логика пользователей и хеширование паролей (UserService), лимит броней / отмена / доступ к чужой брони и публикация
  `BookingConfirmed` после сохранения статуса (BookingService).
  В EventService — `BookingConfirmedHandlerTests`: уменьшение мест, повторная доставка (идемпотентность), событие не
  найдено, нет свободных мест.
- **Интеграционные тесты** (`*.IntegrationTests`) работают с настоящим PostgreSQL через Testcontainers — нужен запущенный
  Docker. Проверяют репозитории и миграции (в т. ч. что в базе сервиса только его таблицы и нет внешних ключей).

## Структура репозитория

```text
.
├── docker-compose.yml        # Zookeeper, Kafka, Redis, 3 БД, 3 сервиса, Prometheus, Jaeger, Grafana
├── prometheus.yml            # какие сервисы и как опрашивает Prometheus
├── grafana/
│   ├── provisioning/         # автоподключение источника данных и дашбордов
│   └── dashboards/           # JSON дашборда «EventAPI — Services Overview»
├── Yandex.slnx               # решение со всеми проектами
├── Shared/
│   ├── Shared.Domain/        # базовая сущность, исключения, роли
│   ├── Shared.Application/   # ApiResponse, пагинация, JwtOptions, KafkaOptions, IUnitOfWork
│   ├── Shared.Contracts/     # ← контракт BookingConfirmed и имя топика
│   └── Shared.Presentation/  # middleware исключений, ответы API, claims
├── UserService/              # Domain / Application / Infrastructure / Presentation / tests, Dockerfile
├── EventService/             # то же + Kafka-подписчик и создание топика
└── BookingService/           # то же + Kafka-издатель
```

В каждой папке сервиса есть свои `README.md`, `CHANGELOG.md` и `Dockerfile` (многоступенчатая сборка; контекст сборки —
корень репозитория, так как нужна папка `Shared`).

## Известные ограничения

- **Нет outbox.** Бронь сначала сохраняется как `Confirmed`, и только потом публикуется событие. Если Kafka недоступна
  дольше трёх попыток публикации, событие теряется (бронь останется подтверждённой, а места не уменьшатся).
  Надёжное решение — паттерн Transactional Outbox.
- **Нет компенсации.** Отмена подтверждённой брони пока не возвращает места (нужно событие `BookingCancelled`).
- **Нет синхронных проверок между сервисами.** Bookings не проверяет, что событие существует и ещё не началось, а Events
  при нехватке мест просто пропускает сообщение. Бронь на несуществующее событие тоже станет `Confirmed`.
- Одна бронь занимает одно место (`Seats = 1`).
