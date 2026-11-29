using AutoMapper;
using EventService.Application.Abstractions.Persistence.Repositories;
using EventService.Application.Abstractions.Services;
using EventService.Application.Abstractions.Services.Caching;
using EventService.Application.Caching;
using EventService.Application.Dtos.Events;
using EventService.Application.Options;
using EventService.Application.Requests.Events;
using EventService.Domain.Entities;
using Microsoft.Extensions.Options;
using Shared.Application.Abstractions.Persistence;
using Shared.Application.Dtos;
using Shared.Domain.Exceptions;

namespace EventService.Application.Services;

public class EventService(
    IEventRepository repository,
    IUnitOfWork unitOfWork,
    IMapper mapper,
    ICacheService cache,
    IOptions<CacheOptions> cacheOptions) : IEventService
{
    private const int TopEventsCount = 10;

    private readonly CacheOptions _cache = cacheOptions.Value;

    public async Task<PaginatedResult<EventDto>> GetEventsAsync(
        EventFilter filter, CancellationToken cancellationToken = default)
    {
        var query = new EventQuery(filter.Title, filter.From, filter.To);

        var totalCount = await repository.CountAsync(query, cancellationToken);
        var data = await repository.GetFilteredAsync(query, filter.Page, filter.PageSize, cancellationToken);

        var items = mapper.Map<IEnumerable<EventDto>>(data);
        var totalPages = (int)Math.Ceiling((double)totalCount / filter.PageSize);

        return new PaginatedResult<EventDto>(items, filter.Page, data.Count, totalPages, totalCount);
    }
    
    public async Task<EventDto> GetEventAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var key = CacheKeys.Event(id);

        var cached = await cache.GetAsync<EventDto>(key, cancellationToken);
        if (cached is not null)
        {
            return cached;
        }

        var data = await repository.GetByIdAsync(id, cancellationToken);
        if (data == null)
        {
            throw new NotFoundException($"Event with id {id} not found");
        }

        var dto = mapper.Map<EventDto>(data);
        await cache.SetAsync(key, dto, _cache.EventTtl, cancellationToken);

        return dto;
    }
    
    public async Task<IReadOnlyList<EventDto>> GetTopEventsAsync(CancellationToken cancellationToken = default)
    {
        var cached = await cache.GetAsync<List<EventDto>>(CacheKeys.TopEvents, cancellationToken);
        if (cached is not null)
        {
            return cached;
        }

        var data = await repository.GetTopAsync(TopEventsCount, cancellationToken);
        var dtos = mapper.Map<List<EventDto>>(data);
        await cache.SetAsync(CacheKeys.TopEvents, dtos, _cache.TopEventsTtl, cancellationToken);

        return dtos;
    }

    public async Task<EventDto> CreateEventAsync(CreateEventRequest request,
        CancellationToken cancellationToken = default)
    {
        var data = mapper.Map<Event>(request);
        data.AvailableSeats = request.TotalSeats;
        await repository.AddAsync(data, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return mapper.Map<EventDto>(data);
    }

    public async Task<EventDto> UpdateEventAsync(Guid id, UpdateEventRequest request,
        CancellationToken cancellationToken = default)
    {
        var data = await repository.GetByIdAsync(id, cancellationToken);
        if (data == null)
        {
            throw new NotFoundException($"Event with id {id} not found");
        }

        mapper.Map(request, data);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        
        await cache.RemoveAsync(CacheKeys.Event(id), cancellationToken);

        return mapper.Map<EventDto>(data);
    }

    public async Task DeleteEventAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var data = await repository.GetByIdAsync(id, cancellationToken);
        if (data == null)
        {
            throw new NotFoundException($"Event with id {id} not found");
        }

        await repository.RemoveAsync(id, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        await cache.RemoveAsync(CacheKeys.Event(id), cancellationToken);
    }
}