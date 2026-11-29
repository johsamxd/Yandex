using EventService.Application.Abstractions.Persistence.Repositories;
using EventService.Application.Abstractions.Services.Caching;
using EventService.Application.Caching;
using EventService.Application.Services;
using EventService.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shared.Application.Abstractions.Persistence;
using Shared.Contracts.Events;

namespace EventService.UnitTests;

/// <summary>
/// Обработчик Kafka-сообщений меняет AvailableSeats, поэтому обязан инвалидировать кеш события —
/// после сохранения в базу и только при реальном изменении данных.
/// </summary>
public class BookingConfirmedHandlerCacheTests
{
    private readonly Mock<IEventRepository> _repository = new();
    private readonly Mock<IProcessedBookingRepository> _processed = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<ICacheService> _cache = new();
    private readonly List<string> _calls = [];
    private readonly BookingConfirmedHandler _handler;

    public BookingConfirmedHandlerCacheTests()
    {
        _handler = new BookingConfirmedHandler(
            _repository.Object, _processed.Object, _unitOfWork.Object, _cache.Object,
            NullLogger<BookingConfirmedHandler>.Instance);

        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("db:save"));
        _cache.Setup(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((key, _) => _calls.Add($"cache:remove:{key}"));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Event NewEvent(int available) => new()
    {
        Id = Guid.NewGuid(),
        Title = "Title",
        StartAt = DateTime.UtcNow.AddDays(1),
        EndAt = DateTime.UtcNow.AddDays(1).AddHours(1),
        TotalSeats = 10,
        AvailableSeats = available
    };

    private static BookingConfirmed Message(Guid eventId, int seats = 1) =>
        new(Guid.NewGuid(), eventId, Guid.NewGuid(), seats, DateTime.UtcNow);

    [Fact]
    public async Task Handle_ReservesSeats_SavesToDatabase_ThenInvalidatesEventCache()
    {
        // Arrange
        var entity = NewEvent(available: 5);
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        // Act
        await _handler.HandleAsync(Message(entity.Id), Ct);

        // Assert
        Assert.Equal(4, entity.AvailableSeats);
        Assert.Equal(new[] { "db:save", $"cache:remove:event:{entity.Id}" }, _calls);
    }

    [Fact]
    public async Task Handle_DoesNotInvalidateTopKey()
    {
        var entity = NewEvent(available: 5);
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        await _handler.HandleAsync(Message(entity.Id), Ct);

        _cache.Verify(c => c.RemoveAsync(CacheKeys.TopEvents, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_EventNotFound_DoesNotTouchCache()
    {
        _repository.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Event?)null);

        await _handler.HandleAsync(Message(Guid.NewGuid()), Ct);

        _cache.Verify(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_NoSeatsLeft_DoesNotTouchCache()
    {
        var entity = NewEvent(available: 0);
        _repository.Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        await _handler.HandleAsync(Message(entity.Id), Ct);

        _cache.Verify(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_DuplicateMessage_DoesNotTouchCache()
    {
        // Arrange
        var entity = NewEvent(available: 5);
        _processed.Setup(p => p.ExistsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        // Act
        await _handler.HandleAsync(Message(entity.Id), Ct);

        // Assert
        Assert.Empty(_calls);
        Assert.Equal(5, entity.AvailableSeats);
    }
}
