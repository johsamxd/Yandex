using EventService.Application.Abstractions.Persistence.Repositories;
using EventService.Application.Abstractions.Services.Caching;
using EventService.Application.Options;
using EventService.Infrastructure.Caching;
using EventService.Infrastructure.Messaging;
using EventService.Infrastructure.Persistence;
using EventService.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Shared.Application.Abstractions.Persistence;

namespace EventService.Infrastructure;

public static class InfrastructureServicesExtensions
{
    public static IServiceCollection AddInfrastructureServices(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(configuration.GetConnectionString("DefaultConnection")));
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IEventRepository, EventRepository>();
        services.AddScoped<IProcessedBookingRepository, ProcessedBookingRepository>();

        // Redis: клиент — тяжёлый потокобезопасный объект, создаётся один раз на всё время жизни приложения.
        // AbortOnConnectFail = false: если Redis недоступен, приложение всё равно стартует,
        // а клиент переподключается в фоне. Короткие таймауты не дают кешу тормозить запросы.
        services.AddSingleton<IConnectionMultiplexer>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<CacheOptions>>().Value;
            var redis = ConfigurationOptions.Parse(options.ConnectionString);
            redis.AbortOnConnectFail = false;
            redis.ConnectTimeout = 2000;
            redis.SyncTimeout = 1000;
            redis.AsyncTimeout = 1000;
            return ConnectionMultiplexer.Connect(redis);
        });
        services.AddSingleton<ICacheService, RedisCacheService>();

        // Порядок важен: hosted-сервисы стартуют в порядке регистрации.
        // Сначала создаём топик, затем запускаем подписчика.
        services.AddHostedService<KafkaTopicInitializer>();
        services.AddHostedService<BookingConfirmedConsumer>();

        return services;
    }
}