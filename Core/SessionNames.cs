using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

public static class SessionNames
{
    // Only a standalone imperative is dispatched without consulting the leader.
    // Questions, compound requests, and quoted examples still go to the model.
    public static string? ResumeCommand(string message)
    {
        var match=Regex.Match(message.Trim(),
            """^(?<name>[^\r\n]{1,180}?)\s*(?:세션|대화)(?:을|를)?\s*(?:다시\s*)?(?:재개|재개해|재개해\s*줘|재개해\s*주세요|이어서\s*진행해\s*(?:줘|주세요))[.!]?$""");
        return match.Success?match.Groups["name"].Value.Trim().Trim('"','\'','‘','’','“','”','`'):null;
    }
}
