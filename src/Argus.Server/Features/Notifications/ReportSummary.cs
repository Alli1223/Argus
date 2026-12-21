using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Argus.Server.Data;
using Argus.Server.Features.Agents;
using Argus.Server.Features.Alerts;
using Argus.Server.Features.Hosts;
using Argus.Server.Features.Metrics;
using Argus.Server.Features.Summary;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Argus.Server.Features.Notifications;

/// <summary>A summary of one person's hosts and alerts over a report period, captured when the report was queued.</summary>
public sealed record ReportSummary(
    ReportKind Kind,
    DateTimeOffset From,
    DateTimeOffset To,
    int HostCount,
    int OfflineHostCount,
    AlertTally AlertsRaised,
    int FiringCount,
    IReadOnlyList<ReportAlert> Firing,
    IReadOnlyList<ReportHost> Hosts,
    IReadOnlyList<ReportServiceFailure> FailedServices,
    ReportUsage? Usage = null)
{
    /// <summary>The most alerts, hosts or services a report lists; the counts still cover them all.</summary>
    public const int MaxListed = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static ReportSummary FromJson(string json) =>
        JsonSerializer.Deserialize<ReportSummary>(json, Json) ?? throw new JsonException("The report is empty.");
}

public sealed record AlertTally(int Critical, int Warning, int Info)
{
    [JsonIgnore]
    public int Total => Critical + Warning + Info;
}

public sealed record ReportAlert(string Title, AlertSeverity Severity, string HostName, DateTimeOffset FiredAt);

/// <param name="Online">Whether the host was reporting when the report was made.</param>
/// <param name="FullestDiskPercent">The fullest filesystem when the report was made.</param>
public sealed record ReportHost(
    string Name,
    bool Online,
    double? CpuAverage,
    double? CpuPeak,
    double? MemoryAverage,
    double? FullestDiskPercent,
    int AlertsRaised,
    double? DiskWriteBytes = null,
    double? DiskReadBytes = null,
    double? NetworkReceivedBytes = null,
    double? NetworkSentBytes = null);

/// <summary>
/// What the hosts wrote, read and moved in the period, beside the period before it and the average of the
/// <paramref name="AveragedPeriods"/> before it that had readings (up to a week of days, or four weeks).
/// </summary>
public sealed record ReportUsage(ReportTotals Period, ReportTotals? Previous, ReportTotals? Average, int AveragedPeriods);

/// <summary>Bytes over one period, for all the hosts together; internet traffic comes from UniFi gateways.</summary>
public sealed record ReportTotals(
    double? DiskWriteBytes,
    double? DiskReadBytes,
    double? NetworkReceivedBytes,
    double? NetworkSentBytes,
    double? InternetDownloadedBytes,
    double? InternetUploadedBytes);

public sealed record ReportServiceFailure(string HostName, string Service, DateTimeOffset Since);

/// <summary>
/// Gathers what a report says: alerts raised in the period, usage from the hourly rollup compared with
/// earlier periods, and the state now.
/// </summary>
public sealed class ReportBuilder(
    ArgusDbContext db, NpgsqlDataSource dataSource, TimeSeriesQueries series, SummaryQueries summaries, IOptions<AgentOptions> agents)
{
    /// <summary>How many earlier periods the average covers: a week of days, or four weeks.</summary>
    public static int ComparedPeriods(ReportKind kind) => kind == ReportKind.Daily ? 7 : 4;

    public async Task<ReportSummary> BuildAsync(
        Guid ownerId, ReportKind kind, DateTimeOffset to, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var from = to - ReportSchedule.Length(kind);
        var hosts = await db.Hosts.AsNoTracking()
            .Where(host => host.OwnerId == ownerId)
            .Select(host => new { host.Id, host.DisplayName, host.LastSeenAt, host.CreatedAt })
            .ToListAsync(cancellationToken);
        var hostIds = hosts.Select(host => host.Id).ToArray();

        var raised = await db.Alerts.AsNoTracking()
            .Where(alert => alert.OwnerId == ownerId && alert.FiredAt >= from && alert.FiredAt < to)
            .GroupBy(alert => new { alert.HostId, alert.Severity })
            .Select(group => new { group.Key.HostId, group.Key.Severity, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var firing = (await db.Alerts.AsNoTracking()
                .Where(alert => alert.OwnerId == ownerId && alert.Status == AlertStatus.Firing)
                .Select(alert => new ReportAlert(alert.Title, alert.Severity, alert.Host!.DisplayName, alert.FiredAt))
                .ToListAsync(cancellationToken))
            .OrderByDescending(alert => alert.Severity)
            .ThenBy(alert => alert.FiredAt)
            .ToList();

        // The period itself is 0; the ones before it, back to the start of the average, follow.
        var length = ReportSchedule.Length(kind);
        var periods = await summaries.GetAsync(
            hosts.ToDictionary(host => host.Id, host => host.CreatedAt),
            [.. Enumerable.Range(0, ComparedPeriods(kind) + 1).Select(n => new PeriodBounds(n, from - n * length, to - n * length))],
            TimeSpan.FromSeconds(agents.Value.CollectionIntervalSeconds),
            now,
            cancellationToken);
        var usage = periods[0].Hosts.ToDictionary(host => host.HostId, host => host.Stats);

        List<ServiceRow> failures;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            failures = [.. await connection.QueryAsync<ServiceRow>(new CommandDefinition(
                "SELECT host_id, service, since FROM host_service_failures WHERE host_id = ANY(@host_ids) ORDER BY since, service",
                new { host_ids = hostIds },
                cancellationToken: cancellationToken))];
        }

        var latest = await series.GetLatestAsync(hostIds, cancellationToken);
        var names = hosts.ToDictionary(host => host.Id, host => host.DisplayName);

        // Hosts that need a look come first: offline, then those with the most alerts.
        var reportHosts = hosts
            .Select(host => new ReportHost(
                host.DisplayName,
                HostAccess.StatusOf(host.LastSeenAt, now, agents.Value) == HostStatus.Online,
                usage.GetValueOrDefault(host.Id)?.CpuAveragePercent,
                usage.GetValueOrDefault(host.Id)?.CpuPeakPercent,
                usage.GetValueOrDefault(host.Id)?.MemoryAveragePercent,
                latest.GetValueOrDefault(host.Id)?.DiskUsedPercent,
                raised.Where(row => row.HostId == host.Id).Sum(row => row.Count),
                usage.GetValueOrDefault(host.Id)?.DiskWriteBytes,
                usage.GetValueOrDefault(host.Id)?.DiskReadBytes,
                usage.GetValueOrDefault(host.Id)?.NetworkReceivedBytes,
                usage.GetValueOrDefault(host.Id)?.NetworkSentBytes))
            .OrderBy(host => host.Online)
            .ThenByDescending(host => host.AlertsRaised)
            .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int Raised(AlertSeverity severity) => raised.Where(row => row.Severity == severity).Sum(row => row.Count);

        return new ReportSummary(
            kind,
            from,
            to,
            reportHosts.Count,
            reportHosts.Count(host => !host.Online),
            new AlertTally(Raised(AlertSeverity.Critical), Raised(AlertSeverity.Warning), Raised(AlertSeverity.Info)),
            firing.Count,
            [.. firing.Take(ReportSummary.MaxListed)],
            [.. reportHosts.Take(ReportSummary.MaxListed)],
            [.. failures.Take(ReportSummary.MaxListed).Select(row => new ReportServiceFailure(
                names.GetValueOrDefault(row.HostId, "Unknown host"),
                row.Service,
                new DateTimeOffset(DateTime.SpecifyKind(row.Since, DateTimeKind.Utc))))],
            Compare(periods));
    }

    /// <summary>The period's totals beside the one before and the average of earlier periods with readings.</summary>
    public static ReportUsage Compare(IReadOnlyList<UsagePeriod> periods)
    {
        static bool HasReadings(UsagePeriod period) => period.Totals.ReportingSeconds is > 0 || period.Internet is not null;

        static ReportTotals Totals(UsagePeriod period) => new(
            period.Totals.DiskWriteBytes,
            period.Totals.DiskReadBytes,
            period.Totals.NetworkReceivedBytes,
            period.Totals.NetworkSentBytes,
            period.Internet?.DownloadedBytes,
            period.Internet?.UploadedBytes);

        var earlier = periods.Skip(1).Where(HasReadings).Select(Totals).ToList();

        double? Average(Func<ReportTotals, double?> value)
        {
            var present = earlier.Select(value).OfType<double>().ToList();
            return present.Count == 0 ? null : present.Average();
        }

        return new ReportUsage(
            Totals(periods[0]),
            periods.Count > 1 && HasReadings(periods[1]) ? Totals(periods[1]) : null,
            earlier.Count == 0
                ? null
                : new ReportTotals(
                    Average(totals => totals.DiskWriteBytes),
                    Average(totals => totals.DiskReadBytes),
                    Average(totals => totals.NetworkReceivedBytes),
                    Average(totals => totals.NetworkSentBytes),
                    Average(totals => totals.InternetDownloadedBytes),
                    Average(totals => totals.InternetUploadedBytes)),
            earlier.Count);
    }

    private sealed class ServiceRow
    {
        public Guid HostId { get; set; }
        public string Service { get; set; } = "";
        public DateTime Since { get; set; }
    }
}

/// <summary>The phrases reports are made of, shared by every kind of channel.</summary>
public static class ReportText
{
    public static string Title(ReportSummary report) =>
        $"{(report.Kind == ReportKind.Daily ? "Daily" : "Weekly")} report, {Dates(report)}";

    /// <summary>The report's days: "16 Sep 2026" for a daily report, "9–16 Sep 2026" for a weekly one.</summary>
    public static string Dates(ReportSummary report)
    {
        var (from, to) = (report.From.UtcDateTime, report.To.UtcDateTime);
        if (report.Kind == ReportKind.Daily)
        {
            return Format(to, "d MMM yyyy");
        }

        return (from.Year == to.Year, from.Month == to.Month) switch
        {
            (true, true) => $"{Format(from, "%d")}–{Format(to, "d MMM yyyy")}",
            (true, false) => $"{Format(from, "d MMM")} – {Format(to, "d MMM yyyy")}",
            _ => $"{Format(from, "d MMM yyyy")} – {Format(to, "d MMM yyyy")}",
        };
    }

    /// <summary>The exact period: "15 Sep 2026, 07:00 to 16 Sep 2026, 07:00 UTC".</summary>
    public static string Period(ReportSummary report) =>
        $"{Format(report.From.UtcDateTime, "d MMM yyyy, HH:mm")} to {Format(report.To.UtcDateTime, "d MMM yyyy, HH:mm")} UTC";

    /// <summary>What needs attention now, or that nothing does: "2 alerts firing, 1 host offline".</summary>
    public static string Headline(ReportSummary report)
    {
        List<string> parts = [];
        if (report.FiringCount > 0)
        {
            parts.Add(Count(report.FiringCount, "alert", "alerts") + " firing");
        }

        if (report.OfflineHostCount > 0)
        {
            parts.Add(Count(report.OfflineHostCount, "host", "hosts") + " offline");
        }

        if (report.FailedServices.Count > 0)
        {
            parts.Add(Count(report.FailedServices.Count, "failed service", "failed services"));
        }

        return parts.Count == 0 ? "All quiet" : string.Join(", ", parts);
    }

    public static string Hosts(ReportSummary report) =>
        report.OfflineHostCount > 0 ? $"{report.HostCount}, {report.OfflineHostCount} offline" : $"{report.HostCount}, all online";

    /// <summary>"4 (1 critical, 3 warning)" or "None".</summary>
    public static string Raised(AlertTally tally)
    {
        if (tally.Total == 0)
        {
            return "None";
        }

        List<string> parts = [];
        if (tally.Critical > 0)
        {
            parts.Add($"{tally.Critical} critical");
        }

        if (tally.Warning > 0)
        {
            parts.Add($"{tally.Warning} warning");
        }

        if (tally.Info > 0)
        {
            parts.Add($"{tally.Info} info");
        }

        return $"{tally.Total} ({string.Join(", ", parts)})";
    }

    /// <summary>
    /// The period's traffic as labelled lines, each compared with the period before and the recent average:
    /// "Disk written: 12.3 GB, up 20% on the day before and down 5% on the 7-day average". Figures no host
    /// reported are left out.
    /// </summary>
    public static List<(string Label, string Value)> Usage(ReportSummary report)
    {
        if (report.Usage is not { } usage)
        {
            return [];
        }

        var daily = report.Kind == ReportKind.Daily;
        var before = daily ? "the day before" : "the week before";
        var average = usage.AveragedPeriods == 1 ? null : $"the {usage.AveragedPeriods}-{(daily ? "day" : "week")} average";

        List<(string Label, string Value)> lines = [];
        void Add(string label, Func<ReportTotals, double?> value)
        {
            if (value(usage.Period) is not { } now)
            {
                return;
            }

            List<string> comparisons = [];
            if (usage.Previous is not null && Change(now, value(usage.Previous), before) is { } change)
            {
                comparisons.Add(change);
            }

            if (average is not null && usage.Average is not null && Change(now, value(usage.Average), average) is { } versus)
            {
                comparisons.Add(versus);
            }

            lines.Add((label, comparisons.Count == 0 ? Bytes(now) : $"{Bytes(now)}, {string.Join(" and ", comparisons)}"));
        }

        Add("Disk written", totals => totals.DiskWriteBytes);
        Add("Disk read", totals => totals.DiskReadBytes);
        Add("Network received", totals => totals.NetworkReceivedBytes);
        Add("Network sent", totals => totals.NetworkSentBytes);
        Add("Internet download", totals => totals.InternetDownloadedBytes);
        Add("Internet upload", totals => totals.InternetUploadedBytes);
        return lines;
    }

    /// <summary>
    /// "up 20% on the day before", "down 5% on …" or "about the same as …"; null when there is nothing to
    /// compare with.
    /// </summary>
    public static string? Change(double now, double? before, string what)
    {
        if (before is not > 0)
        {
            return null;
        }

        var percent = (now - before.Value) / before.Value * 100;
        var size = Math.Abs(percent);
        return size < 1
            ? $"about the same as {what}"
            : $"{(percent > 0 ? "up" : "down")} {size.ToString(size < 10 ? "0.#" : "0", CultureInfo.InvariantCulture)}% on {what}";
    }

    /// <summary>Bytes in binary units, as the web app shows them: "1.5 GB".</summary>
    public static string Bytes(double? bytes)
    {
        if (bytes is not { } value)
        {
            return "–";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var unit = 0;
        while (Math.Abs(value) >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string Percent(double? value) =>
        value is { } number ? number.ToString("0.#", CultureInfo.InvariantCulture) + "%" : "–";

    public static string Time(DateTimeOffset time) => Format(time.UtcDateTime, "d MMM, HH:mm 'UTC'");

    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    private static string Format(DateTime time, string format) => time.ToString(format, CultureInfo.InvariantCulture);
}
