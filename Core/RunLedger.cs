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

    internal void Record(WorkerAnswer answer, ReviewCheck[] checks, string state, string project,bool inputsChanged=false)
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
                status = inputsChanged || observed == null ? "unverified" : observed.ExitCode != 0 ? "fail" : "pass";
                evidence = inputsChanged ? check.Evidence : observed == null ? MissingReceipt(answer.Commands, project, c.Method) : observed.Command + " · 종료 코드 " + observed.ExitCode;
            }
            Evidence.RemoveAll(e => e.Id == c.Id);
            Evidence.Add(new(c.Id, status, evidence, state, answer.Session, observed));
        }
    }

    private static bool TryNormalizeDirectory(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            string candidate = raw;
            if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !uri.IsFile ||
                    !string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
                    raw.Contains('?') || raw.Contains('#')) return false;
                candidate = uri.LocalPath;
                // Windows exposes file://localhost/C:/... as \\localhost\C:\...
                const string localhost = @"\\localhost\";
                if (candidate.StartsWith(localhost, StringComparison.OrdinalIgnoreCase) &&
                    Path.IsPathFullyQualified(candidate[localhost.Length..]))
                    candidate = candidate[localhost.Length..];
            }
            if (!Path.IsPathFullyQualified(candidate) || candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static bool SameDirectory(string? actual, string expected) =>
        TryNormalizeDirectory(actual, out var a) && TryNormalizeDirectory(expected, out var b) &&
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string MissingReceipt(List<CommandReceipt> receipts, string project, string method)
    {
        const string prefix = "지정한 명령의 종료 기록 없음";
        if (receipts.Count == 0) return prefix + " (비교 가능한 명령 기록 0건)";
        var tags = receipts.TakeLast(3).Select(r =>
        {
            string folder = string.IsNullOrWhiteSpace(r.Directory) ? "폴더 누락" :
                !TryNormalizeDirectory(r.Directory, out _) ? "폴더 해석 불가" :
                SameDirectory(r.Directory, project) ? "기대 폴더 일치" : "다른 폴더";
            string exe = ExecutableName(r.Command.Trim(), out _);
            if (exe.EndsWith(".exe", StringComparison.Ordinal)) exe = exe[..^4];
            string label = exe is "powershell" or "pwsh" or "cmd" or "dotnet" or "git" or "node" or "npm" or "python" or "bash" or "sh" ? exe : "기타";
            string match = MatchesCommand(r.Command, method) ? "명령 일치" : "명령 불일치";
            return $"{label}/{folder}/{match}";
        });
        return $"{prefix} (총 {receipts.Count}건 · {string.Join(", ", tags)})";
    }

    private static string ExecutableName(string invocation, out int end)
    {
        end = 0;
        if (invocation.Length == 0) return "";
        int start = 0;
        if (invocation[0] is '"' or '\'')
        {
            start = 1;
            end = invocation.IndexOf(invocation[0], start);
            if (end < 0) return "";
        }
        else while (end < invocation.Length && !char.IsWhiteSpace(invocation[end])) end++;
        string path = invocation[start..end];
        if (start != 0) end++;
        if (end < invocation.Length && !char.IsWhiteSpace(invocation[end])) return "";
        return Path.GetFileName(path).ToLowerInvariant();
    }

    internal static bool MatchesCommand(string actual, string expected)
    {
        actual = actual.Trim();
        expected = expected.Trim();
        if (actual.Equals(expected, StringComparison.Ordinal)) return true;
        if (!TryUnwrapPowerShell(actual, out string payload)) return false;
        if (payload == expected) return true;
        if (payload.Length < 2) return false;
        if (payload[0] == '"' && payload[^1] == '"')
            return payload[1..^1].Trim() == expected ||
                ReadDoubleQuoted(payload, windows: true) == expected ||
                ReadDoubleQuoted(payload, windows: false) == expected || ReadQuotedWord(payload) == expected;
        return ReadQuotedWord(payload) == expected;
    }

    // A composite receipt may request a separate run, but can never establish its result.
    internal static bool ContainsCommandStep(string actual,string method)
    {
        if(!TryUnwrapPowerShell(actual.Trim(),out string payload))return false;
        method=method.Trim();
        bool HasStep(string? script)
        {
            if(script==null)return false;
            int start=0;
            while((start=script.IndexOf(method,start,StringComparison.Ordinal))>=0)
            {
                int end=start+method.Length;
                string before=script[..start].TrimEnd(' ','\t');
                string after=script[end..].TrimStart(' ','\t');
                if((before.Length==0 || before[^1] is '\n' or ';' or '{') &&
                    (after.Length==0 || after[0] is '\r' or '\n' or ';' or '}' or '|'))return true;
                start=end;
            }
            return false;
        }
        if(method.Length==0)return false;
        if(HasStep(payload))return true;
        if(payload.Length<2)return false;
        if(payload[0]=='"' && payload[^1]=='"')
            return HasStep(payload[1..^1]) || HasStep(ReadDoubleQuoted(payload,true)) || HasStep(ReadDoubleQuoted(payload,false));
        return HasStep(ReadQuotedWord(payload));
    }

    private static bool TryUnwrapPowerShell(string invocation, out string payload)
    {
        payload = "";
        if (ExecutableName(invocation, out int i) is not ("powershell" or "powershell.exe" or "pwsh" or "pwsh.exe")) return false;
        while (i < invocation.Length)
        {
            while (i < invocation.Length && char.IsWhiteSpace(invocation[i])) i++;
            int start = i;
            while (i < invocation.Length && !char.IsWhiteSpace(invocation[i])) i++;
            switch (invocation[start..i].ToLowerInvariant())
            {
                case "-command":
                    payload = invocation[i..].Trim();
                    return payload.Length > 0;
                case "-noprofile": case "-nologo": case "-noninteractive": continue;
                default: return false;
            }
        }
        return false;
    }

    private static string? ReadDoubleQuoted(string token, bool windows)
    {
        var result = new System.Text.StringBuilder();
        for (int i = 1; i < token.Length;)
        {
            int start = i;
            while (i < token.Length && token[i] == '\\') i++;
            int slashes = i - start;
            if (i == token.Length) return null;
            char c = token[i++];
            if (!windows && c == '\n')
            {
                result.Append('\\', slashes / 2);
                if (slashes % 2 == 0) result.Append(c);
                continue;
            }
            bool quote = c == '"';
            result.Append('\\', quote ? slashes / 2 : windows ? slashes : c is '$' or '`' ? slashes / 2 : (slashes + 1) / 2);
            if (quote && slashes % 2 == 0)
            {
                if (i == token.Length) return result.ToString();
                if (!windows || token[i++] != '"') return null;
            }
            result.Append(c);
        }
        return null;
    }

    // Codex can render a single argv element as adjacent quoted segments.
    private static string? ReadQuotedWord(string token)
    {
        var result = new System.Text.StringBuilder();
        for (int i = 0; i < token.Length;)
        {
            char quote = token[i++];
            if (quote == '\\' && i < token.Length && token[i] == '\'')
            {
                result.Append(token[i++]);
                continue;
            }
            if (quote is not ('\'' or '"')) return null;
            while (i < token.Length && token[i] != quote)
            {
                char c = token[i++];
                if (quote == '"' && c == '\\' && i < token.Length && token[i] is ('"' or '\\' or '$' or '\u0060'))
                    c = token[i++];
                else if (quote == '"' && c is ('$' or '\u0060')) return null;
                result.Append(c);
            }
            if (i == token.Length) return null;
            i++;
        }
        return result.ToString();
    }
}
