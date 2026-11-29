using EventService.Application.Abstractions.Persistence.Repositories;
using EventService.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Shared.Application.Abstractions.Persistence;

namespace EventService.UnitTests;

public class TopEventsRepositoryTests : IDisposable
{
    private readonly TestServiceProvider _provider = new();
    private readonly IServiceScope _scope;
    private readonly IEventRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public TopEventsRepositoryTests()
    {
        _scope = _provider.CreateScope();
        _repository = _scope.ServiceProvider.GetRequiredService<IEventRepository>();
        _unitOfWork = _scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
    }

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Event> SeedAsync(string title, int total, int available)
    {
        var entity = new Event
        {
            Id = Guid.NewGuid(),
            Title = title,
            StartAt = DateTime.UtcNow.AddDays(1),
            EndAt = DateTime.UtcNow.AddDays(1).AddHours(2),
            TotalSeats = total,
            AvailableSeats = available
        };
        await _repository.AddAsync(entity, Ct);
        await _unitOfWork.SaveChangesAsync(Ct);
        return entity;
    }

    [Fact]
    public async Task GetTop_OrdersBySoldPercentage_NotByAbsoluteNumber()
    {
        // Arrange: 5/10 = 50%, 90/1000 = 9%, 9/10 = 90%, 0/10 = 0%
        await SeedAsync("fifty", total: 10, available: 5);
        await SeedAsync("nine-percent-but-big", total: 1000, available: 910);
        await SeedAsync("ninety", total: 10, available: 1);
        await SeedAsync("none-sold", total: 10, available: 10);

        // Act
        var result = await _repository.GetTopAsync(10, Ct);

        // Assert
        Assert.Equal(new[] { "ninety", "fifty", "nine-percent-but-big", "none-sold" }, result.Select(e => e.Title));
    }

    [Fact]
    public async Task GetTop_ReturnsAtMostRequestedCount()
    {
        for (var i = 0; i < 15; i++)
        {
            await SeedAsync($"event-{i}", total: 100, available: 100 - i);
        }

        var result = await _repository.GetTopAsync(10, Ct);

        Assert.Equal(10, result.Count);
        // самый «продаваемый» первым: event-14 (14%)
        Assert.Equal("event-14", result[0].Title);
    }

    [Fact]
    public async Task GetTop_SkipsEventsWithZeroTotalSeats()
    {
        await SeedAsync("broken", total: 0, available: 0);
        await SeedAsync("normal", total: 10, available: 9);

        var result = await _repository.GetTopAsync(10, Ct);

        Assert.Equal(new[] { "normal" }, result.Select(e => e.Title));
    }

    [Fact]
    public async Task GetTop_EmptyDatabase_ReturnsEmptyList()
    {
        Assert.Empty(await _repository.GetTopAsync(10, Ct));
    }
}
