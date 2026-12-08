internal sealed record ReportSelection(HashSet<string> Sections, string Materials,
    DateTime? From, DateTime? To)
{
    private static readonly string[] AllSections = ["summary", "security", "timeline", "notes", "materials"];

    internal static ReportSelection Read(HttpRequest request, string format, DateTimeOffset? from, DateTimeOffset? to)
    {
        var q = request.Query;
        var preset = Store.EnumValue((string?)q["preset"] ?? "full", "Шаблон",
            "full", "management", "operations");
        var materials = Store.EnumValue((string?)q["materials"] ?? "all", "Состав материалов",
            "all", "images", "documents", "none");
        var sections = q.TryGetValue("sections", out var value)
            ? value.ToString().Split(',').Select(s => Store.EnumValue(s, "Раздел отчёта", AllSections)).ToArray()
            : preset switch
            {
                "management" => ["summary", "security", "materials"],
                "operations" => ["security", "timeline", "materials"],
                _ => AllSections,
            };
        if (format is not ("html" or "pdf") &&
            (from is not null || to is not null || q.ContainsKey("preset") || q.ContainsKey("sections") ||
                q.ContainsKey("materials")))
            throw new RequestError("Параметры конструктора применяются к HTML и PDF.");
        return new(sections.ToHashSet(), materials, from?.UtcDateTime, to?.UtcDateTime);
    }

    internal Investigations.CaseDetail Apply(Investigations.CaseDetail report)
    {
        if (From is null && To is null && Materials == "all" && Sections.Contains("materials"))
            return report;
        var start = From ?? report.From;
        var end = To ?? report.To;
        if (start < report.From || end > report.To || start > end)
            throw new RequestError("Период отчёта должен входить в период дела.");
        var events = report.Events.Where(item => item.OccurredAt >= start && item.OccurredAt <= end).ToArray();
        var ids = events.Select(item => item.Id).ToHashSet();
        var materials = report.Materials.Where(item => Sections.Contains("materials") &&
            Materials != "none" && (item.EventId is null || ids.Contains(item.EventId.Value)) &&
            (Materials != "images" || item.ContentType == "image/png") &&
            (Materials != "documents" || item.ContentType != "image/png")).ToArray();
        return report with { From = start, To = end, Events = events, Materials = materials };
    }
}
