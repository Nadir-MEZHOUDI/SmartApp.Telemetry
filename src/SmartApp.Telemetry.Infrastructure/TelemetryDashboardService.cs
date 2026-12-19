using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartApp.Telemetry.Core;

namespace SmartApp.Telemetry.Infrastructure;

public sealed class TelemetryDashboardService(IDbContextFactory<TelemetryDbContext> factory)
{
    public async Task<DashboardOverview> GetOverviewAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var today = AlgeriaTime.StartOfDayUtc(AlgeriaTime.Today);
        var apps = await db.Applications.AsNoTracking().OrderBy(x => x.Name).ToListAsync(cancellationToken);

        var stats = await db.Installations.AsNoTracking()
            .GroupBy(x => x.ApplicationId)
            .Select(group => new
            {
                ApplicationId = group.Key,
                Total = group.LongCount(),
                ActiveToday = group.LongCount(x => x.LastSeenAt >= today),
                Active7 = group.LongCount(x => x.LastSeenAt >= now.AddDays(-7)),
                Active30 = group.LongCount(x => x.LastSeenAt >= now.AddDays(-30))
            })
            .ToDictionaryAsync(x => x.ApplicationId, cancellationToken);

        var applicationSummaries = apps.Select(app => stats.TryGetValue(app.Id, out var appStats)
            ? new ApplicationSummary(app.Id, app.Name, app.Slug, app.IsEnabled, appStats.Total, appStats.ActiveToday, appStats.Active7, appStats.Active30)
            : new ApplicationSummary(app.Id, app.Name, app.Slug, app.IsEnabled, 0, 0, 0, 0)).ToList();

        var eventsToday = await db.TelemetryEvents.LongCountAsync(x => x.OccurredAt >= today, cancellationToken);
        var errorsToday = await db.ErrorOccurrences.LongCountAsync(x => x.OccurredAt >= today, cancellationToken);
        var errorInstallationsToday = await db.ErrorOccurrences
            .Where(x => x.OccurredAt >= today)
            .Select(x => x.InstallationId)
            .Distinct()
            .LongCountAsync(cancellationToken);

        return new DashboardOverview(
            applicationSummaries.Sum(x => x.Installations),
            applicationSummaries.Sum(x => x.ActiveToday),
            applicationSummaries.Sum(x => x.Active7Days),
            applicationSummaries.Sum(x => x.Active30Days),
            eventsToday,
            errorsToday,
            applicationSummaries.Sum(x => x.Installations) - errorInstallationsToday,
            applicationSummaries);
    }

    public async Task<DashboardApplication?> GetApplicationAsync(string slug, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var normalizedSlug = slug.Trim().ToLowerInvariant();
        var application = await db.Applications.AsNoTracking().SingleOrDefaultAsync(
            x => x.Slug == normalizedSlug,
            cancellationToken);
        if (application is null) return null;

        var now = DateTime.UtcNow;
        var summary = await BuildSummaryAsync(db, application, now, cancellationToken);

        var activityRows = await db.TelemetryEvents.AsNoTracking()
            .Where(x => x.ApplicationId == application.Id && x.OccurredAt >= now.AddDays(-30))
            .GroupBy(x => x.OccurredAt.AddHours(AlgeriaTime.UtcOffsetHours).Date)
            .Select(group => new
            {
                Date = group.Key,
                Installations = group.Select(x => x.InstallationId).Distinct().LongCount()
            })
            .ToListAsync(cancellationToken);
        var activity = activityRows
            .OrderBy(x => x.Date)
            .Select(x => new ChartPoint(x.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), x.Installations))
            .ToList();

        var versions = await CountGroupedAsync(db, application.Id, x => x.CurrentVersion, cancellationToken);
        var countries = await CountGroupedAsync(db, application.Id, x => x.CountryCode, cancellationToken);
        var operatingSystems = await CountGroupedAsync(db, application.Id, x => x.OperatingSystem, cancellationToken);
        var architectures = await CountGroupedAsync(db, application.Id, x => x.Architecture, cancellationToken);
        var languages = await CountGroupedAsync(db, application.Id, x => x.Language, cancellationToken);

        var featureEvents = await db.TelemetryEvents.AsNoTracking()
            .Where(x => x.ApplicationId == application.Id && x.EventName == "feature_used" && x.OccurredAt >= now.AddDays(-90))
            .Select(x => x.PropertiesJson)
            .ToListAsync(cancellationToken);
        var features = featureEvents
            .Select(ReadFeature)
            .Where(x => x is not null)
            .GroupBy(x => x!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CountItem(group.Key, group.LongCount()))
            .OrderByDescending(x => x.Count)
            .Take(20)
            .ToList();

        var recentErrors = await db.ErrorGroups.AsNoTracking()
            .Where(x => x.ApplicationId == application.Id)
            .OrderByDescending(x => x.LastSeenAt)
            .Take(20)
            .Select(x => ToErrorListItem(x))
            .ToListAsync(cancellationToken);

        return new DashboardApplication(summary, activity, versions, countries, operatingSystems, architectures, languages, features, recentErrors);
    }

    public async Task<ErrorDetails?> GetErrorAsync(string slug, Guid errorId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var normalizedSlug = slug.Trim().ToLowerInvariant();
        var group = await db.ErrorGroups.AsNoTracking()
            .Join(db.Applications, error => error.ApplicationId, app => app.Id, (error, app) => new { error, app.Slug })
            .Where(x => x.Slug == normalizedSlug && x.error.Id == errorId)
            .Select(x => x.error)
            .SingleOrDefaultAsync(cancellationToken);
        if (group is null) return null;

        var occurrences = await db.ErrorOccurrences.AsNoTracking()
            .Where(x => x.ErrorGroupId == group.Id)
            .OrderByDescending(x => x.OccurredAt)
            .Take(50)
            .Select(x => new ErrorOccurrenceView(x.InstallationId, x.AppVersion, x.Message, x.StackTrace, x.OccurredAt, x.ContextJson))
            .ToListAsync(cancellationToken);

        return new ErrorDetails(
            group.Id,
            group.Title,
            group.ExceptionType,
            group.TotalOccurrences,
            group.AffectedInstallations,
            group.FirstSeenAt,
            group.LastSeenAt,
            group.FirstSeenVersion,
            group.LastSeenVersion,
            group.IsResolved,
            group.IsRegressed,
            group.ResolvedAt,
            group.ResolvedInVersion,
            occurrences);
    }

    public async Task<DashboardErrorPage> GetErrorsAsync(
        string? applicationSlug,
        string? status,
        string? search,
        string? version,
        DateTime? from,
        DateTime? to,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.ErrorGroups.AsNoTracking()
            .Join(db.Applications.AsNoTracking(), error => error.ApplicationId, application => application.Id,
                (error, application) => new { Error = error, Application = application });

        if (!string.IsNullOrWhiteSpace(applicationSlug))
        {
            var normalizedSlug = applicationSlug.Trim().ToLowerInvariant();
            query = query.Where(x => x.Application.Slug == normalizedSlug);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(x => x.Error.Title.Contains(term) || x.Error.ExceptionType.Contains(term));
        }
        if (!string.IsNullOrWhiteSpace(version))
        {
            var requestedVersion = version.Trim();
            query = query.Where(x => x.Error.FirstSeenVersion == requestedVersion || x.Error.LastSeenVersion == requestedVersion);
        }
        if (from.HasValue)
        {
            var fromUtc = AlgeriaTime.StartOfDayUtc(DateOnly.FromDateTime(from.Value));
            query = query.Where(x => x.Error.LastSeenAt >= fromUtc);
        }
        if (to.HasValue)
        {
            var toUtc = AlgeriaTime.StartOfDayUtc(DateOnly.FromDateTime(to.Value).AddDays(1));
            query = query.Where(x => x.Error.LastSeenAt < toUtc);
        }

        switch (status?.Trim().ToLowerInvariant())
        {
            case "open":
                query = query.Where(x => !x.Error.IsResolved && !x.Error.IsRegressed);
                break;
            case "resolved":
                query = query.Where(x => x.Error.IsResolved);
                break;
            case "regressed":
                query = query.Where(x => x.Error.IsRegressed);
                break;
        }

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.Error.LastSeenAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var items = rows.Select(x => new DashboardErrorRow(
            x.Error.Id,
            x.Application.Name,
            x.Application.Slug,
            x.Error.Title,
            x.Error.ExceptionType,
            x.Error.TotalOccurrences,
            x.Error.AffectedInstallations,
            x.Error.FirstSeenAt,
            x.Error.LastSeenAt,
            x.Error.FirstSeenVersion,
            x.Error.LastSeenVersion,
            StatusOf(x.Error))).ToList();

        return new DashboardErrorPage(total, page, pageSize, items);
    }

    /// <summary>Errors from the reporting installation this close to a report are shown next to it.</summary>
    public static readonly TimeSpan FeedbackErrorWindow = TimeSpan.FromDays(2);

    public async Task<DashboardFeedbackPage> GetFeedbackAsync(
        string? applicationSlug,
        FeedbackStatus? status,
        FeedbackKind? kind,
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.Feedbacks.AsNoTracking()
            .Join(db.Applications.AsNoTracking(), feedback => feedback.ApplicationId, application => application.Id,
                (feedback, application) => new { Feedback = feedback, Application = application });

        if (!string.IsNullOrWhiteSpace(applicationSlug))
        {
            var normalizedSlug = applicationSlug.Trim().ToLowerInvariant();
            query = query.Where(x => x.Application.Slug == normalizedSlug);
        }
        if (status.HasValue)
            query = query.Where(x => x.Feedback.Status == status.Value);
        if (kind.HasValue)
            query = query.Where(x => x.Feedback.Kind == kind.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(x => x.Feedback.Description.Contains(term)
                || (x.Feedback.Page != null && x.Feedback.Page.Contains(term))
                || (x.Feedback.Organization != null && x.Feedback.Organization.Contains(term))
                || (x.Feedback.Contact != null && x.Feedback.Contact.Contains(term)));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.Feedback.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var items = new List<DashboardFeedbackRow>(rows.Count);
        foreach (var x in rows)
        {
            var from = x.Feedback.WrittenAt - FeedbackErrorWindow;
            var to = x.Feedback.WrittenAt + FeedbackErrorWindow;
            var errors = await db.ErrorOccurrences.AsNoTracking()
                .CountAsync(o => o.ApplicationId == x.Feedback.ApplicationId
                    && o.InstallationId == x.Feedback.InstallationId
                    && o.OccurredAt >= from && o.OccurredAt <= to, cancellationToken);
            items.Add(new DashboardFeedbackRow(
                x.Feedback.Id,
                x.Application.Name,
                x.Application.Slug,
                x.Feedback.InstallationId,
                x.Feedback.Kind,
                x.Feedback.Description,
                x.Feedback.Page,
                x.Feedback.AppVersion,
                x.Feedback.ReporterName,
                x.Feedback.Contact,
                x.Feedback.Organization,
                x.Feedback.Status,
                x.Feedback.DeveloperNote,
                x.Feedback.WrittenAt,
                x.Feedback.CreatedAt,
                errors));
        }

        return new DashboardFeedbackPage(total, page, pageSize, items);
    }

    /// <summary>Error groups the reporting installation hit around the time of the report, most recent first.</summary>
    public async Task<IReadOnlyList<FeedbackRelatedError>> GetFeedbackErrorsAsync(Guid feedbackId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var feedback = await db.Feedbacks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == feedbackId, cancellationToken);
        if (feedback is null) return [];

        var from = feedback.WrittenAt - FeedbackErrorWindow;
        var to = feedback.WrittenAt + FeedbackErrorWindow;
        var occurrences = await db.ErrorOccurrences.AsNoTracking()
            .Where(o => o.ApplicationId == feedback.ApplicationId
                && o.InstallationId == feedback.InstallationId
                && o.OccurredAt >= from && o.OccurredAt <= to)
            .Join(db.ErrorGroups.AsNoTracking(), o => o.ErrorGroupId, g => g.Id, (o, g) => new { o.ErrorGroupId, g.Title, o.OccurredAt, o.AppVersion })
            .ToListAsync(cancellationToken);

        return occurrences
            .GroupBy(x => x.ErrorGroupId)
            .Select(g => new FeedbackRelatedError(g.Key, g.First().Title, g.Count(), g.Max(x => x.OccurredAt), g.OrderByDescending(x => x.OccurredAt).First().AppVersion))
            .OrderByDescending(x => x.LastOccurredAt)
            .Take(20)
            .ToList();
    }

    public async Task<DashboardInstallationPage> GetInstallationsAsync(
        string? applicationSlug,
        string? version,
        string? country,
        string? operatingSystem,
        string? architecture,
        string? language,
        int activeWithinDays,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.Installations.AsNoTracking()
            .Join(db.Applications.AsNoTracking(), installation => installation.ApplicationId, application => application.Id,
                (installation, application) => new { Installation = installation, Application = application });

        if (!string.IsNullOrWhiteSpace(applicationSlug))
        {
            var normalizedSlug = applicationSlug.Trim().ToLowerInvariant();
            query = query.Where(x => x.Application.Slug == normalizedSlug);
        }
        if (!string.IsNullOrWhiteSpace(version))
            query = query.Where(x => x.Installation.CurrentVersion == version.Trim());
        if (!string.IsNullOrWhiteSpace(country))
        {
            var normalizedCountry = country.Trim().ToUpperInvariant();
            query = query.Where(x => x.Installation.CountryCode == normalizedCountry);
        }
        if (!string.IsNullOrWhiteSpace(operatingSystem))
            query = query.Where(x => x.Installation.OperatingSystem == operatingSystem.Trim());
        if (!string.IsNullOrWhiteSpace(architecture))
            query = query.Where(x => x.Installation.Architecture == architecture.Trim());
        if (!string.IsNullOrWhiteSpace(language))
            query = query.Where(x => x.Installation.Language == language.Trim());
        if (activeWithinDays > 0)
            query = query.Where(x => x.Installation.LastSeenAt >= DateTime.UtcNow.AddDays(-activeWithinDays));

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.Installation.LastSeenAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var items = rows.Select(x => new DashboardInstallationRow(
            x.Installation.InstallationId,
            x.Application.Name,
            x.Application.Slug,
            x.Installation.CurrentVersion,
            x.Installation.CountryCode,
            x.Installation.OperatingSystem,
            x.Installation.Architecture,
            x.Installation.Language,
            x.Installation.FirstSeenAt,
            x.Installation.LastSeenAt)).ToList();

        return new DashboardInstallationPage(total, page, pageSize, items);
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string? applicationSlug, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var events = db.TelemetryEvents.AsNoTracking().Where(x => x.AppVersion != null);
        var installations = db.Installations.AsNoTracking().Where(x => x.CurrentVersion != null);

        if (!string.IsNullOrWhiteSpace(applicationSlug))
        {
            var applicationId = await FindApplicationIdAsync(db, applicationSlug, cancellationToken);
            if (applicationId is null) return [];
            events = events.Where(x => x.ApplicationId == applicationId.Value);
            installations = installations.Where(x => x.ApplicationId == applicationId.Value);
        }

        var fromEvents = await events.Select(x => x.AppVersion!).Distinct().ToListAsync(cancellationToken);
        var fromInstallations = await installations.Select(x => x.CurrentVersion!).Distinct().ToListAsync(cancellationToken);

        return fromEvents.Concat(fromInstallations)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x, VersionComparer)
            .ToList();
    }

    public async Task<DashboardRunPage> GetRunsAsync(
        string? applicationSlug,
        string? version,
        DateOnly date,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var start = AlgeriaTime.StartOfDayUtc(date);
        var end = AlgeriaTime.StartOfDayUtc(date.AddDays(1));
        var events = db.TelemetryEvents.AsNoTracking().Where(x => x.OccurredAt >= start && x.OccurredAt < end);

        if (!string.IsNullOrWhiteSpace(applicationSlug))
        {
            var applicationId = await FindApplicationIdAsync(db, applicationSlug, cancellationToken);
            if (applicationId is null) return new DashboardRunPage(date, 0, page, pageSize, [], []);
            events = events.Where(x => x.ApplicationId == applicationId.Value);
        }

        var versionRows = await events
            .GroupBy(x => x.AppVersion)
            .Select(group => new { Version = group.Key, Installations = group.Select(x => x.InstallationId).Distinct().LongCount() })
            .ToListAsync(cancellationToken);
        var versions = versionRows
            .Select(x => new CountItem(x.Version ?? "unknown", x.Installations))
            .OrderByDescending(x => x.Name, VersionComparer)
            .ToList();

        if (!string.IsNullOrWhiteSpace(version))
        {
            var requestedVersion = version.Trim();
            events = events.Where(x => x.AppVersion == requestedVersion);
        }

        var grouped = events
            .GroupBy(x => new { x.ApplicationId, x.InstallationId })
            .Select(group => new
            {
                group.Key.ApplicationId,
                group.Key.InstallationId,
                Version = group.Max(x => x.AppVersion),
                Starts = group.LongCount(x => x.EventName == "app_started"),
                Events = group.LongCount(),
                FirstAt = group.Min(x => x.OccurredAt),
                LastAt = group.Max(x => x.OccurredAt)
            });

        var total = await grouped.LongCountAsync(cancellationToken);
        var rows = await grouped
            .OrderByDescending(x => x.LastAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var applicationIds = rows.Select(x => x.ApplicationId).Distinct().ToList();
        var installationIds = rows.Select(x => x.InstallationId).Distinct().ToList();
        var applications = await db.Applications.AsNoTracking()
            .Where(x => applicationIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var installations = (await db.Installations.AsNoTracking()
                .Where(x => applicationIds.Contains(x.ApplicationId) && installationIds.Contains(x.InstallationId))
                .ToListAsync(cancellationToken))
            .ToDictionary(x => (x.ApplicationId, x.InstallationId));

        var items = rows.Select(x =>
        {
            var application = applications.GetValueOrDefault(x.ApplicationId);
            var installation = installations.GetValueOrDefault((x.ApplicationId, x.InstallationId));
            return new DashboardRunRow(
                x.InstallationId,
                application?.Name ?? "—",
                application?.Slug ?? string.Empty,
                x.Version,
                installation?.CountryCode,
                installation?.OperatingSystem,
                installation?.Architecture,
                x.Starts,
                x.Events,
                x.FirstAt,
                x.LastAt);
        }).ToList();

        return new DashboardRunPage(date, total, page, pageSize, versions, items);
    }

    private static Task<Guid?> FindApplicationIdAsync(TelemetryDbContext db, string slug, CancellationToken cancellationToken)
    {
        var normalizedSlug = slug.Trim().ToLowerInvariant();
        return db.Applications.AsNoTracking()
            .Where(x => x.Slug == normalizedSlug)
            .Select(x => (Guid?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static readonly Comparer<string> VersionComparer = Comparer<string>.Create((left, right) =>
        Version.TryParse(left, out var a) && Version.TryParse(right, out var b)
            ? a.CompareTo(b)
            : string.Compare(left, right, StringComparison.OrdinalIgnoreCase));

    private static async Task<ApplicationSummary> BuildSummaryAsync(TelemetryDbContext db, Application application, DateTime now, CancellationToken cancellationToken)
    {
        var today = AlgeriaTime.StartOfDayUtc(AlgeriaTime.Today);
        var stats = await db.Installations.AsNoTracking()
            .Where(x => x.ApplicationId == application.Id)
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Total = group.LongCount(),
                ActiveToday = group.LongCount(x => x.LastSeenAt >= today),
                Active7 = group.LongCount(x => x.LastSeenAt >= now.AddDays(-7)),
                Active30 = group.LongCount(x => x.LastSeenAt >= now.AddDays(-30))
            })
            .SingleOrDefaultAsync(cancellationToken);

        return new ApplicationSummary(
            application.Id,
            application.Name,
            application.Slug,
            application.IsEnabled,
            stats?.Total ?? 0,
            stats?.ActiveToday ?? 0,
            stats?.Active7 ?? 0,
            stats?.Active30 ?? 0);
    }

    private static async Task<List<CountItem>> CountGroupedAsync(
        TelemetryDbContext db,
        Guid applicationId,
        Expression<Func<Installation, string?>> selector,
        CancellationToken cancellationToken)
    {
        var rows = await db.Installations.AsNoTracking()
            .Where(x => x.ApplicationId == applicationId)
            .GroupBy(selector)
            .Select(group => new { Key = group.Key, Count = group.LongCount() })
            .ToListAsync(cancellationToken);
        return rows
            .Where(x => !string.IsNullOrWhiteSpace(x.Key))
            .GroupBy(x => x.Key!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CountItem(group.Key, group.Sum(x => x.Count)))
            .OrderByDescending(x => x.Count)
            .ToList();
    }

    private static string? ReadFeature(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("feature", out var feature) ? feature.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ErrorListItem ToErrorListItem(ErrorGroup group)
    {
        var status = StatusOf(group);
        return new ErrorListItem(group.Id, group.Title, group.ExceptionType, group.TotalOccurrences, group.AffectedInstallations, group.FirstSeenAt, group.LastSeenAt, group.FirstSeenVersion, group.LastSeenVersion, status);
    }

    private static string StatusOf(ErrorGroup group) =>
        group.IsRegressed ? "Regressed" : group.IsResolved ? "Resolved" : "Open";
}
