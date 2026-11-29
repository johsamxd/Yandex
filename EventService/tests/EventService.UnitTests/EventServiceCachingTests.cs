using EventService.Application;
using EventService.Application.Abstractions.Persistence.Repositories;
using EventService.Application.Abstractions.Services;
using EventService.Application.Abstractions.Services.Caching;
using EventService.Application.Caching;
using EventService.Application.Dtos.Events;
using EventService.Application.Options;
using EventService.Application.Requests.Events;
using EventService.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shared.Application.Abstractions.Persistence;
using Shared.Domain.Exceptions;

namespace EventService.UnitTests;

/// <summary>
/// Cache-Aside для событий. Репозиторий, Unit of Work и кеш подменены заглушками,
/// поэтому тесты проверяют именно логику кеширования: попадание, промах, инвалидацию и порядок операций.
/// </summary>
public class EventServiceCachingTests : IDisposable
{
    private static readonly TimeSpan EventTtl = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan TopTtl = TimeSpan.FromSeconds(60);

    private readonly Mock<IEventRepository> _repository = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<ICacheService> _cache = new();
    private readonly List<string> _calls = [];

    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;
    private readonly IEventService _service;

    public EventServiceCachingTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplicationServices();
        services.AddSingleton(_repository.Object);
        services.AddSingleton(_unitOfWork.Object);
        services.AddSingleton(_cache.Object);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new CacheOptions
        {
            EventTtlSeconds = 300,
            TopEventsTtlSeconds = 60
        }));

        _provider = services.BuildServiceProvider();
        _scope = _provider.CreateScope();
        _service = _scope.ServiceProvider.GetRequiredService<IEventService>();

        // Журнал порядка операций: проверяем «сначала база, потом кеш»
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("db:save"));
        _cache.Setup(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((key, _) => _calls.Add($"cache:remove:{key}"));
    }

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Event NewEvent(Guid? id = null, int total = 100, int available = 100) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Title = "Title",
        Description = "Description",
        StartAt = DateTime.UtcNow.AddDays(1),
        EndAt = DateTime.UtcNow.AddDays(1).AddHours(2),
        TotalSeats = total,
        AvailableSeats = available
    };

    private static EventDto NewDto(Guid id) =>
        new(id, "Cached", "Cached description", DateTime.UtcNow, DateTime.UtcNow.AddHours(1), 100, 42);

    // ===== GET /events/{id}: попадание =====

    [Fact]
    public async Task GetEvent_CacheHit_ReturnsCachedValue_AndDoesNotCallRepository()
    {
        // Arrange
        var id = Guid.NewGuid();
        var cached = NewDto(id);
        _cache.Setup(c => c.GetAsync<EventDto>(CacheKeys.Event(id), It.IsAny<CancellationToken>()))
            .ReturnsAsync(cached);

        // Act
        var result = await _service.GetEventAsync(id, Ct);

        // Assert
        Assert.Equal(cached, result);
        _repository.Verify(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _cache.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<EventDto>(), It.IsAny<TimeSpan>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // ===== GET /events/{id}: промах =====

    [Fact]
    public async Task GetEvent_CacheMiss_LoadsFromRepository_AndStoresInCacheWithTtl()
    {
        // Arrange
        var entity = NewEvent();
        _cache.Setup(c => c.GetAsync<EventDto>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EventDto?)null);
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        // Act
        var result = await _service.GetEventAsync(entity.Id, Ct);

        // Assert
        Assert.Equal(entity.Id, result.Id);
        _repository.Verify(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()), Times.Once);
        _cache.Verify(c => c.SetAsync(
            CacheKeys.Event(entity.Id),
            It.Is<EventDto>(d => d.Id == entity.Id && d.Title == entity.Title),
            EventTtl,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetEvent_CacheMissAndNotInDatabase_ThrowsNotFound_AndCachesNothing()
    {
        // Arrange
        _cache.Setup(c => c.GetAsync<EventDto>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EventDto?)null);
        _repository.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Event?)null);

        // Act + Assert
        await Assert.ThrowsAsync<NotFoundException>(() => _service.GetEventAsync(Guid.NewGuid(), Ct));
        _cache.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<EventDto>(), It.IsAny<TimeSpan>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetEvent_SecondCall_IsServedFromCache()
    {
        // Arrange — кеш-заглушка с настоящим поведением «записал — прочитал»
        var entity = NewEvent();
        EventDto? stored = null;
        _cache.Setup(c => c.GetAsync<EventDto>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => stored);
        _cache.Setup(c => c.SetAsync(It.IsAny<string>(), It.IsAny<EventDto>(), It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, EventDto, TimeSpan, CancellationToken>((_, value, _, _) => stored = value);
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        // Act
        await _service.GetEventAsync(entity.Id, Ct);
        await _service.GetEventAsync(entity.Id, Ct);

        // Assert — в базу сходили один раз
        _repository.Verify(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ===== Инвалидация при записи =====

    [Fact]
    public async Task UpdateEvent_SavesToDatabase_ThenInvalidatesEventKey()
    {
        // Arrange
        var entity = NewEvent();
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);
        var request = new UpdateEventRequest("New title", "New description",
            DateTime.UtcNow.AddDays(2), DateTime.UtcNow.AddDays(2).AddHours(1));

        // Act
        await _service.UpdateEventAsync(entity.Id, request, Ct);

        // Assert — ключ удалён, и только ПОСЛЕ сохранения в базу
        Assert.Equal(new[] { "db:save", $"cache:remove:event:{entity.Id}" }, _calls);
    }

    [Fact]
    public async Task UpdateEvent_NotFound_DoesNotTouchCache()
    {
        // Arrange
        _repository.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Event?)null);
        var request = new UpdateEventRequest("t", "d", DateTime.UtcNow, DateTime.UtcNow.AddHours(1));

        // Act
        await Assert.ThrowsAsync<NotFoundException>(() => _service.UpdateEventAsync(Guid.NewGuid(), request, Ct));

        // Assert
        _cache.Verify(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteEvent_SavesToDatabase_ThenInvalidatesEventKey()
    {
        // Arrange
        var entity = NewEvent();
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        // Act
        await _service.DeleteEventAsync(entity.Id, Ct);

        // Assert
        Assert.Equal(new[] { "db:save", $"cache:remove:event:{entity.Id}" }, _calls);
    }

    [Fact]
    public async Task DeleteEvent_NotFound_DoesNotTouchCache()
    {
        _repository.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Event?)null);

        await Assert.ThrowsAsync<NotFoundException>(() => _service.DeleteEventAsync(Guid.NewGuid(), Ct));

        _cache.Verify(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAndDelete_DoNotInvalidateTopKey_ItLivesByTtl()
    {
        // Arrange
        var entity = NewEvent();
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);
        var request = new UpdateEventRequest("t", "d", DateTime.UtcNow, DateTime.UtcNow.AddHours(1));

        // Act
        await _service.UpdateEventAsync(entity.Id, request, Ct);
        await _service.DeleteEventAsync(entity.Id, Ct);

        // Assert
        _cache.Verify(c => c.RemoveAsync(CacheKeys.TopEvents, It.IsAny<CancellationToken>()), Times.Never);
    }

    // ===== GET /events/top =====

    [Fact]
    public async Task GetTopEvents_CacheHit_DoesNotCallRepository()
    {
        // Arrange
        var cached = new List<EventDto> { NewDto(Guid.NewGuid()), NewDto(Guid.NewGuid()) };
        _cache.Setup(c => c.GetAsync<List<EventDto>>(CacheKeys.TopEvents, It.IsAny<CancellationToken>()))
            .ReturnsAsync(cached);

        // Act
        var result = await _service.GetTopEventsAsync(Ct);

        // Assert
        Assert.Equal(2, result.Count);
        _repository.Verify(r => r.GetTopAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetTopEvents_CacheMiss_LoadsTop10FromRepository_AndStoresWithTopTtl()
    {
        // Arrange
        var events = Enumerable.Range(0, 3).Select(i => NewEvent(total: 10, available: i)).ToList();
        _cache.Setup(c => c.GetAsync<List<EventDto>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<EventDto>?)null);
        _repository.Setup(r => r.GetTopAsync(10, It.IsAny<CancellationToken>())).ReturnsAsync(events);

        // Act
        var result = await _service.GetTopEventsAsync(Ct);

        // Assert
        Assert.Equal(3, result.Count);
        _repository.Verify(r => r.GetTopAsync(10, It.IsAny<CancellationToken>()), Times.Once);
        _cache.Verify(c => c.SetAsync(
            "events:top10",
            It.Is<List<EventDto>>(l => l.Count == 3),
            TopTtl,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetTopEvents_EmptyResult_IsCachedToo()
    {
        // Arrange
        _cache.Setup(c => c.GetAsync<List<EventDto>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<EventDto>?)null);
        _repository.Setup(r => r.GetTopAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Event>());

        // Act
        var result = await _service.GetTopEventsAsync(Ct);

        // Assert
        Assert.Empty(result);
        _cache.Verify(c => c.SetAsync("events:top10", It.IsAny<List<EventDto>>(), TopTtl,
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
