namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>Collects every problem a page shows, so one failure lists all of them rather than the first.</summary>
public static class Problems
{
    public static IEnumerable<string> Prefixed(string kind, IEnumerable<string> items) => items.Select(i => kind + ": " + i);

    /// <summary>Console and page errors, unhandled promise rejections, failed same-origin requests, CSP violations,
    /// blocked writes and feed requests refused for the budget, of a session.</summary>
    public static async Task<List<string>> RuntimeAsync(PageSession s, Func<string, bool>? ignoreConsole = null, Func<string, bool>? ignoreRequest = null)
    {
        var list = new List<string>();
        list.AddRange(Prefixed("console error", s.ConsoleErrors.Where(e => ignoreConsole?.Invoke(e) != true)));
        list.AddRange(Prefixed("page error", s.PageErrors));
        list.AddRange(Prefixed("unhandled rejection", await s.UnhandledRejectionsAsync()));
        list.AddRange(Prefixed("failed request", s.FailedRequests.Where(e => ignoreRequest?.Invoke(e) != true)));
        list.AddRange(Prefixed("CSP violation", await s.CspViolationsAsync()));
        list.AddRange(Prefixed("write attempted", s.BlockedWrites));
        list.AddRange(Prefixed("feed request over budget", s.RefusedFeedRequests));
        return list;
    }

    public static void AssertNone(string label, IReadOnlyCollection<string> problems) =>
        Assert.True(problems.Count == 0, $"{label}: {problems.Count} problem(s)\n  " + string.Join("\n  ", problems));
}
