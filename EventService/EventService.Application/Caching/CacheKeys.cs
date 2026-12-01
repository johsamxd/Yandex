namespace EventService.Application.Caching;

/// <summary>Все ключи кеша собраны в одном месте.</summary>
public static class CacheKeys
{
    /// <summary>Топ-10 самых популярных событий (живёт по TTL).</summary>
    public const string TopEvents = "events:top10";

    /// <summary>Отдельное событие: <c>event:{id}</c> (инвалидируется при изменении).</summary>
    public static string Event(Guid id) => $"event:{id}";
}
