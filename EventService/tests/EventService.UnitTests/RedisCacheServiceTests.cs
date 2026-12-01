using EventService.Application.Dtos.Events;
using EventService.Infrastructure.Caching;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using StackExchange.Redis;

namespace EventService.UnitTests;

/// <summary>
/// Кеш деградирует без ошибки: если Redis недоступен, ошибки не пробрасываются, чтение превращается в промах.
/// </summary>
public class RedisCacheServiceTests
{
    private readonly Mock<IConnectionMultiplexer> _connection = new();

    private RedisCacheService CreateService() =>
        new(_connection.Object, NullLogger<RedisCacheService>.Instance);

    private static EventDto Dto() =>
        new(Guid.NewGuid(), "t", "d", DateTime.UtcNow, DateTime.UtcNow.AddHours(1), 10, 5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NotConnected_Get_ReturnsNull_WithoutCallingRedis()
    {
        _connection.SetupGet(c => c.IsConnected).Returns(false);

        var result = await CreateService().GetAsync<EventDto>("event:1", Ct);

        Assert.Null(result);
        _connection.Verify(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object>()), Times.Never);
    }

    [Fact]
    public async Task NotConnected_SetAndRemove_DoNotThrow()
    {
        _connection.SetupGet(c => c.IsConnected).Returns(false);
        var service = CreateService();

        var exception = await Record.ExceptionAsync(async () =>
        {
            await service.SetAsync("event:1", Dto(), TimeSpan.FromMinutes(1), Ct);
            await service.RemoveAsync("event:1", Ct);
        });

        Assert.Null(exception);
    }

    [Fact]
    public async Task RedisThrows_Get_ReturnsNull_SetAndRemove_DoNotThrow()
    {
        // Arrange — соединение «живое», но любое обращение к базе Redis падает
        _connection.SetupGet(c => c.IsConnected).Returns(true);
        _connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object>()))
            .Throws(new InvalidOperationException("Redis exploded"));
        var service = CreateService();

        // Act
        var value = await service.GetAsync<EventDto>("event:1", Ct);
        var exception = await Record.ExceptionAsync(async () =>
        {
            await service.SetAsync("event:1", Dto(), TimeSpan.FromMinutes(1), Ct);
            await service.RemoveAsync("event:1", Ct);
        });

        // Assert
        Assert.Null(value);
        Assert.Null(exception);
    }

    [Fact]
    public async Task Get_ValidJson_IsDeserialized()
    {
        // Arrange
        var dto = Dto();
        var json = System.Text.Json.JsonSerializer.Serialize(dto,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var database = new Mock<IDatabase>();
        database.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)json);
        _connection.SetupGet(c => c.IsConnected).Returns(true);
        _connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);

        // Act
        var result = await CreateService().GetAsync<EventDto>($"event:{dto.Id}", Ct);

        // Assert
        Assert.Equal(dto.Id, result!.Id);
        Assert.Equal(dto.AvailableSeats, result.AvailableSeats);
    }

    [Fact]
    public async Task Get_CorruptedJson_IsTreatedAsMiss()
    {
        // Arrange
        var database = new Mock<IDatabase>();
        database.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)"{ this is not json");
        _connection.SetupGet(c => c.IsConnected).Returns(true);
        _connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);

        // Act
        var result = await CreateService().GetAsync<EventDto>("event:1", Ct);

        // Assert
        Assert.Null(result);
    }
}
