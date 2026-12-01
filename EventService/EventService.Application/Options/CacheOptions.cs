namespace EventService.Application.Options;

/// <summary>
/// Настройки кеша. Секция конфигурации — <c>Redis</c>.
/// В Docker переопределяется переменными окружения, например <c>Redis__ConnectionString=redis:6379</c>.
/// </summary>
public class CacheOptions
{
    public const string SectionName = "Redis";

    /// <summary>Строка подключения к Redis (host:port[,опции]).</summary>
    public string ConnectionString { get; set; } = "localhost:6379";

    /// <summary>
    /// TTL события по идентификатору. Основной механизм актуальности — инвалидация при записи,
    /// TTL лишь страхует от пропущенной инвалидации (например, Redis был недоступен в момент записи).
    /// </summary>
    public int EventTtlSeconds { get; set; } = 300;

    /// <summary>TTL топ-10. Единственный механизм обновления этого кеша.</summary>
    public int TopEventsTtlSeconds { get; set; } = 60;

    public TimeSpan EventTtl => TimeSpan.FromSeconds(EventTtlSeconds);

    public TimeSpan TopEventsTtl => TimeSpan.FromSeconds(TopEventsTtlSeconds);
}
