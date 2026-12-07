using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

public sealed partial class ConversationStore
{
    internal static string CaseSignature(string action,WorkerPermission request)
    {
        using var json=JsonDocument.Parse(request.Details);
        var p=json.RootElement;
        string Field(string key)=>p.TryGetProperty(key,out var value)?value.ToString():"";
        string command=Field("command"), context=command+" "+Field("reason")+" "+Field("permissions")+" "+Field("additionalPermissions");
        return Signature(action,request.Kind,command,context,Field("networkApprovalContext").Length>0);
    }
    internal static string Signature(string action,string kind,string command,string context,bool network=false)
    {
        var tool=Regex.Match(command,@"\b(dotnet|git|npm|cargo|p4)(?:\.exe)?['""]?\s+(build|test|restore|status|diff|run|check|describe)\b",RegexOptions.IgnoreCase);
        string family=tool.Success?tool.Groups[1].Value.ToLowerInvariant()+" "+tool.Groups[2].Value.ToLowerInvariant():"기타";
        string target=Regex.IsMatch(context,@"%temp%|\$env:temp\b|[\\/]temp[\\/]",RegexOptions.IgnoreCase)?"임시 폴더 언급":
            network?"네트워크":"범위 미분류";
        return string.Join(" / ",action,kind,family,target);
    }

    internal string PriorCases(string project,string run,string signature)
    {
        using var q=db.CreateCommand();
        q.CommandText="""
            WITH matches AS (
              SELECT *,row_number() OVER(PARTITION BY project,run ORDER BY updated DESC,rowid DESC) n
              FROM worker_cases WHERE signature=$s AND run<>$run AND updated>=unixepoch()-90*86400
                AND (project=$p OR $specific))
            SELECT project=$p, decision, alternative, outcome, verification,strategy,clicks FROM matches WHERE n=1
            ORDER BY (project=$p) DESC, updated DESC LIMIT 2
            """;
        q.Parameters.AddWithValue("$p",ProjectKey(project));q.Parameters.AddWithValue("$run",run);
        q.Parameters.AddWithValue("$s",signature);q.Parameters.AddWithValue("$specific",!signature.Contains(" / 기타 / "));
        using var reader=q.ExecuteReader();var results=new List<object>();
        while(reader.Read())results.Add(new{sameProject=reader.GetBoolean(0),decision=reader.GetString(1),
            alternative=reader.GetBoolean(0)?reader.GetString(2):"다른 프로젝트의 세부 지시는 생략",
            worker=reader.GetString(3),verification=reader.GetString(4),strategy=reader.GetString(5),userResponses=reader.GetInt32(6)});
        return FormatNotes(results);
    }
    internal void ObserveCase(string project,string run,string worker,string signature,string decision,string alternative="",string strategy="other")
    {
        using var q=db.CreateCommand();
        q.CommandText="""
            INSERT INTO worker_cases VALUES($p,$r,$w,$s,$d,$a,$strategy,$clicked,'결과 미수신','검증 미관찰',unixepoch())
            ON CONFLICT(project,run,worker,signature) DO UPDATE SET decision=$d,alternative=$a,strategy=$strategy,clicks=clicks+$clicked,updated=unixepoch();
            DELETE FROM worker_cases WHERE updated<unixepoch()-90*86400 OR rowid IN
              (SELECT rowid FROM worker_cases ORDER BY updated DESC,rowid DESC LIMIT -1 OFFSET 512);
            """;
        q.Parameters.AddWithValue("$p",ProjectKey(project));q.Parameters.AddWithValue("$r",run);q.Parameters.AddWithValue("$w",worker);
        q.Parameters.AddWithValue("$strategy",strategy is "workspace_output" or "independent_review" or "read_only" ?strategy:"other");
        q.Parameters.AddWithValue("$clicked",decision is "사용자 승인" or "사용자 거절"?1:0);
        q.Parameters.AddWithValue("$s",signature);q.Parameters.AddWithValue("$d",decision);q.Parameters.AddWithValue("$a",alternative[..Math.Min(alternative.Length,500)]);
        q.ExecuteNonQuery();
    }
    internal void CaseOutcome(string project,string run,string worker,string outcome,string? verification=null)
    {
        using var q=db.CreateCommand();
        q.CommandText="UPDATE worker_cases SET outcome=$o WHERE project=$p AND run=$r AND worker=$w;";
        if(verification!=null){q.CommandText+=" UPDATE worker_cases SET verification=$v WHERE project=$p AND run=$r;";q.Parameters.AddWithValue("$v",verification);}
        q.Parameters.AddWithValue("$p",ProjectKey(project));q.Parameters.AddWithValue("$r",run);q.Parameters.AddWithValue("$w",worker);
        q.Parameters.AddWithValue("$o",outcome);q.ExecuteNonQuery();
    }
}
