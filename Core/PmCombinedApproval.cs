using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

// A project delegation for a single P4 connection and local working directory.
public sealed record PmPerforceRead(string Server,string User,string Client,string Directory)
{
    public static PmPerforceRead? From(WorkerPermission request)
    {
        if(request.Kind!="명령 실행" || PmApprovalRule.Signature(request)==null)return null;
        var details=JsonNode.Parse(request.Details)!;
        if(details["additionalPermissions"]!=null || details["permissions"]!=null ||
            details["environmentId"]?.ToString() is string environment && environment!="local")return null;
        var command=details["command"]!.ToString().Trim();
        string shell=Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
        var wrapper="\""+shell+"\" -Command '";
        if(command.StartsWith(wrapper,StringComparison.OrdinalIgnoreCase) && command.EndsWith("'"))
            command=command[wrapper.Length..^1];
        // Accept a single invocation. Unknown flags (including print -o), shell operators,
        // redirects and command substitutions must never qualify as a read-only query.
        var match=Regex.Match(command,@"\Ap4(?:\.exe)? +-p +(?<server>[a-zA-Z0-9.:-]+) +-u +(?<user>[\w.-]+) +-c +(?<client>[\w.-]+) +(?:where|files|filelog|changes|fstat|have|opened|dirs|describe)(?: +(?:-s|-l|-m +[0-9]+|[\w./@#:%*][\w./@#:%*\\-]*))*\z",RegexOptions.CultureInvariant);
        if(!match.Success)return null;
        return new(match.Groups["server"].Value,match.Groups["user"].Value,match.Groups["client"].Value,Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Directory)));
    }
}
public sealed record PmCombinedApproval(bool Perforce,string? RequestId)
{
    public static PmCombinedApproval? Parse(string message)
    {
        var match=Regex.Match(message.Trim(),@"\A(?:이번\s*(?:요청(?:은|을)?\s*)?)?(?:요청\s+(?<id>[0-9a-f]{32})\s+)?(?:(?<p4>(?:읽기\s*전용\s*)?(?:퍼포스|perforce|p4)\s*조회)(?:는|를|도)?\s*)?(?:허용|승인)(?:할\s*거고|할게요?|하고|해\s*주고|해줘|해)[.,!\s]+(?:그리고\s+)?(?:이후로|이후|앞으로|다음부터)(?:는|도)?\s*(?:이런\s*(?:건|요청은)\s*)?(?:알아서|자동(?:으로)?)\s*(?:승인|허용)(?:해\s*줘|해\s*주세요|해)[.!]?\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        return match.Success?new(match.Groups["p4"].Success,match.Groups["id"].Success?match.Groups["id"].Value:null):null;
    }
}
