namespace EventService.Application.Abstractions.Services.Caching;

/// <summary>
/// Абстракция кеша. Слой Application не знает про Redis — реализация лежит в Infrastructure.
/// </summary>
public interface ICacheService
{
    /// <summary>Значение по ключу или <c>null</c> (промах кеша, ошибка кеша, повреждённые данные).</summary>
    Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class;

    /// <summary>Записать значение с временем жизни.</summary>
    Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken = default)
        where T : class;

    /// <summary>Удалить значение (инвалидация).</summary>
    Task RemoveAsync(string key, CancellationToken cancellationToken = default);
}
