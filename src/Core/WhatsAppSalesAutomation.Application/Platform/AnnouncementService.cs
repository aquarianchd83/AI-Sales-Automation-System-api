using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Application.Platform;

public class AnnouncementService : IAnnouncementService
{
    private readonly IApplicationDbContext _context;
    private readonly IDateTimeProvider _dateTime;
    private readonly IPlatformAuditService _auditService;
    private readonly IMemoryCache? _cache;

    /// <summary>
    /// The active banner is read by every signed-in user on every page load, so the switched-on rows are held in memory. Announcements are
    /// platform-wide (no tenant), so one entry serves everyone. Create, update and delete drop it at once; the lifetime only covers an edit
    /// this process did not make (another instance, a hand-run SQL fix). The start/end window is checked on every read, not cached.
    /// </summary>
    public const string ActiveCacheKey = "announcements:switched-on";
    public static readonly TimeSpan ActiveCacheLifetime = TimeSpan.FromSeconds(60);

    public AnnouncementService(IApplicationDbContext context, IDateTimeProvider dateTime, IPlatformAuditService auditService, IMemoryCache? cache = null)
    {
        _context = context;
        _dateTime = dateTime;
        _auditService = auditService;
        _cache = cache;
    }

    public async Task<IReadOnlyList<AnnouncementDto>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await _context.Announcements
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new AnnouncementDto(a.Id, a.Title, a.Body, a.Severity, a.IsActive, a.StartsAtUtc, a.EndsAtUtc, a.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AnnouncementDto>> GetActiveAsync(CancellationToken cancellationToken = default)
    {
        var now = _dateTime.UtcNow;
        var switchedOn = await GetSwitchedOnAsync(cancellationToken);

        return switchedOn
            .Where(a => (a.StartsAtUtc == null || a.StartsAtUtc <= now) && (a.EndsAtUtc == null || a.EndsAtUtc >= now))
            .ToList();
    }

    /// <summary>Every announcement with IsActive set, newest first - the cached part of <see cref="GetActiveAsync"/>.</summary>
    private async Task<IReadOnlyList<AnnouncementDto>> GetSwitchedOnAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null && _cache.TryGetValue(ActiveCacheKey, out IReadOnlyList<AnnouncementDto>? cached) && cached is not null)
            return cached;

        IReadOnlyList<AnnouncementDto> rows = await _context.Announcements.AsNoTracking()
            .Where(a => a.IsActive)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new AnnouncementDto(a.Id, a.Title, a.Body, a.Severity, a.IsActive, a.StartsAtUtc, a.EndsAtUtc, a.CreatedAt))
            .ToListAsync(cancellationToken);

        _cache?.Set(ActiveCacheKey, rows, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ActiveCacheLifetime, Size = 1 });
        return rows;
    }

    private void InvalidateActive() => _cache?.Remove(ActiveCacheKey);

    public async Task<AnnouncementDto> CreateAsync(CreateAnnouncementRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default)
    {
        var announcement = new Announcement
        {
            Title = request.Title.Trim(),
            Body = request.Body.Trim(),
            Severity = request.Severity,
            IsActive = true,
            StartsAtUtc = request.StartsAtUtc,
            EndsAtUtc = request.EndsAtUtc,
            CreatedByUserId = actorUserId
        };

        _context.Announcements.Add(announcement);
        await _context.SaveChangesAsync(cancellationToken);
        InvalidateActive();

        await _auditService.LogAsync(actorUserId, actorEmail, PlatformAuditActions.AnnouncementCreated, details: announcement.Title, cancellationToken: cancellationToken);

        return ToDto(announcement);
    }

    public async Task<AnnouncementDto> UpdateAsync(Guid id, UpdateAnnouncementRequest request, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default)
    {
        var announcement = await _context.Announcements.FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
            ?? throw new NotFoundException(nameof(Announcement), id);

        announcement.Title = request.Title.Trim();
        announcement.Body = request.Body.Trim();
        announcement.Severity = request.Severity;
        announcement.IsActive = request.IsActive;
        announcement.StartsAtUtc = request.StartsAtUtc;
        announcement.EndsAtUtc = request.EndsAtUtc;

        await _context.SaveChangesAsync(cancellationToken);
        InvalidateActive();

        await _auditService.LogAsync(actorUserId, actorEmail, PlatformAuditActions.AnnouncementUpdated, details: announcement.Title, cancellationToken: cancellationToken);

        return ToDto(announcement);
    }

    public async Task DeleteAsync(Guid id, Guid actorUserId, string actorEmail, CancellationToken cancellationToken = default)
    {
        var announcement = await _context.Announcements.FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
            ?? throw new NotFoundException(nameof(Announcement), id);

        _context.Announcements.Remove(announcement);
        await _context.SaveChangesAsync(cancellationToken);
        InvalidateActive();

        await _auditService.LogAsync(actorUserId, actorEmail, PlatformAuditActions.AnnouncementDeleted, details: announcement.Title, cancellationToken: cancellationToken);
    }

    private static AnnouncementDto ToDto(Announcement a) =>
        new(a.Id, a.Title, a.Body, a.Severity, a.IsActive, a.StartsAtUtc, a.EndsAtUtc, a.CreatedAt);
}
