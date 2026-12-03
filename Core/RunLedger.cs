namespace LocalWorkbench.Core;

public sealed record CompletionCriterion(string Id, string Kind, string Method, bool Required = true);
public sealed record CommandReceipt(string Command, int ExitCode, string? Directory = null);
public sealed record VerifiedCriterion(string Id, string Status, string Evidence, string State, string Session, CommandReceipt? Command);
public sealed class RunLedger
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Goal { get; set; } = "";
    public CompletionCriterion[] Criteria { get; set; } = [];
    public bool Closed { get; set; }
    public bool NeedsReview { get; set; }
    public int Assignments { get; set; }
    public int Writes { get; set; }
    public List<VerifiedCriterion> Evidence { get; set; } = [];
    public List<string> Proposals { get; set; } = [];
    public HashSet<string> Failures { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Unresolved { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<WorkerRun> Attempts { get; set; } = [];
    public List<string> Amendments { get; set; } = [];
    public int? Changelist { get; set; }

    public static bool Valid(CompletionCriterion[]? criteria) => criteria is { Length: > 0 and <= 32 }
        && criteria.All(c => c != null && !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.Method)
            && c.Kind is "command" or "review" && c.Id.Length <= 100)
        && criteria.Any(c => c.Required) && criteria.Select(c => c.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == criteria.Length;

    public void Invalidate() { NeedsReview = true; Evidence.Clear(); }
    public IEnumerable<string> Missing(string state) => Criteria.Where(c => c.Required &&
        !Evidence.Any(e => e.Id == c.Id && e.State == state && e.Status == "pass")).Select(c => c.Id);

    internal void Record(WorkerAnswer answer, ReviewCheck[] checks, string state, string project)
    {
        foreach (var c in Criteria)
        {
            var check = checks.Where(x => x.Criterion == c.Id).OrderBy(x => x.Status == "fail" ? 0 : x.Status == "unverified" ? 1 : 2).FirstOrDefault();
            if (check == null) continue;
            CommandReceipt? observed = null;
            string status = check.Status, evidence = check.Evidence;
            if (c.Kind == "command")
            {
                observed = answer.Commands.LastOrDefault(r => SameDirectory(r.Directory, project) && MatchesCommand(r.Command, c.Method));
                status = observed == null ? "unverified" : observed.ExitCode != 0 ? "fail" : check.Status;
                evidence = observed == null ? "지정한 명령의 종료 기록 없음" : observed.Command + " · 종료 코드 " + observed.ExitCode;
            }
            Evidence.RemoveAll(e => e.Id == c.Id);
            Evidence.Add(new(c.Id, status, evidence, state, answer.Session, observed));
        }
    }

    private static bool SameDirectory(string? actual, string expected) => actual != null &&
        (Path.IsPathFullyQualified(actual) && Path.GetFullPath(actual).Equals(Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase));

    private static bool MatchesCommand(string actual, string expected)
    {
        if (actual.Trim() == expected.Trim()) return true;
        // Codex on Windows reports the shell invocation as well as its command.
        int split = actual.IndexOf(" -Command ", StringComparison.OrdinalIgnoreCase);
        if (split < 0) return false;
        string shell = Path.GetFileNameWithoutExtension(actual[..split].Trim().Trim('"'));
        if (!shell.Equals("powershell", StringComparison.OrdinalIgnoreCase) && !shell.Equals("pwsh", StringComparison.OrdinalIgnoreCase)) return false;
        string body = actual[(split + 10)..].Trim();
        if (body.Length >= 2 && body[0] == '"' && body[^1] == '"') body = body[1..^1];
        return body == expected.Trim();
    }
}
