using System.Text.Json;
using EventService.Application.Abstractions.Services.Caching;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace EventService.Infrastructure.Caching;

/// <summary>
/// Реализация кеша на Redis. Значения хранятся как JSON-строки.
/// <para>
/// Устойчивость: любая ошибка Redis (недоступен, таймаут, повреждённые данные) логируется и не пробрасывается —
/// чтение превращается в промах, запись и удаление пропускаются, а запрос идёт напрямую в базу.
/// Если соединение сейчас разорвано, обращение к Redis вообще не выполняется (быстрый отказ без ожидания таймаута).
/// </para>
/// </summary>
public sealed class RedisCacheService(
    IConnectionMultiplexer connection,
    ILogger<RedisCacheService> logger) : ICacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
    {
        try
        {
            if (!connection.IsConnected)
            {
                logger.LogWarning("Redis is not connected, cache miss for {Key}", key);
                return null;
            }

            var value = await connection.GetDatabase().StringGetAsync(key);
            if (value.IsNullOrEmpty)
            {
                logger.LogDebug("Cache miss for {Key}", key);
                return null;
            }

            logger.LogDebug("Cache hit for {Key}", key);
            return JsonSerializer.Deserialize<T>(value.ToString(), JsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Повреждённые данные или недоступный Redis — считаем промахом
            logger.LogWarning(ex, "Cache read failed for {Key}, falling back to the database", key);
            return null;
        }
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken = default)
        where T : class
    {
        try
        {
            if (!connection.IsConnected)
            {
                logger.LogWarning("Redis is not connected, skipping cache write for {Key}", key);
                return;
            }

            var json = JsonSerializer.Serialize(value, JsonOptions);
            await connection.GetDatabase().StringSetAsync(key, json, ttl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Cache write failed for {Key}", key);
        }
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!connection.IsConnected)
            {
                // Запись в кеш устареет сама по TTL
                logger.LogWarning("Redis is not connected, cannot invalidate {Key}; entry will expire by TTL", key);
                return;
            }

            await connection.GetDatabase().KeyDeleteAsync(key);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Cache invalidation failed for {Key}; entry will expire by TTL", key);
        }
    }
}
