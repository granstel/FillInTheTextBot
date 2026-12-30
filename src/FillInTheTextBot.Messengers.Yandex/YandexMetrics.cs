using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using FillInTheTextBot.Services;

namespace FillInTheTextBot.Messengers.Yandex;

internal static class YandexMetrics
{
    private static readonly Meter Meter = new(Telemetry.ScopeName);

    private static readonly Counter<long> RequestsByTimeZone = Meter.CreateCounter<long>(
        "yandex_requests_by_timezone", description: "Yandex requests by meta.timezone, excluding ping");

    // Произвольные значения из запроса не должны создавать новые серии в Prometheus.
    private static readonly FrozenSet<string> TimeZoneIds = TimeZoneInfo.GetSystemTimeZones(skipSorting: true)
        .Select(zone => zone.Id)
        .Append("UTC")
        .Append("Etc/UTC")
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static void RecordRequest(string timeZoneId)
    {
        var label = string.IsNullOrWhiteSpace(timeZoneId)
            ? "missing"
            : TimeZoneIds.TryGetValue(timeZoneId, out var id) ? id : "invalid";

        RequestsByTimeZone.Add(1, new KeyValuePair<string, object>("timezone", label));
    }
}
