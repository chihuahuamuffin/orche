using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

public sealed record HandoffEdit(string Scope,string Id,string Op,string? Version=null,string? Text=null);
public sealed record HandoffNote(string Scope,string Id,string Text,string Version,long Updated,string Source);
public sealed partial class ConversationStore
{
    private static readonly JsonSerializerOptions PromptJson=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal static string FormatNotes(object notes)=>JsonSerializer.Serialize(notes,PromptJson);
    private const int ActiveDays=14;
    private static long Cutoff => DateTimeOffset.UtcNow.AddDays(-ActiveDays).ToUnixTimeSeconds();
    private static string ProjectKey(string project)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)).ToUpperInvariant();
    public List<HandoffNote> Notes(string project,string? search=null,bool includeOld=false)
    {
        using var q=db.CreateCommand();
        q.CommandText="""
            SELECT scope,id,body,version,updated,source FROM handoff_notes
            WHERE scope IN ('*',$p) AND ($all OR updated >= $cut)
              AND (instr(lower(body || ' ' || id),lower($query))>0)
            ORDER BY updated DESC,id LIMIT $limit
            """;
        string key=ProjectKey(project);
        q.Parameters.AddWithValue("$p",key);q.Parameters.AddWithValue("$all",includeOld || search!=null);
        q.Parameters.AddWithValue("$cut",Cutoff);q.Parameters.AddWithValue("$query",search??"");
        q.Parameters.AddWithValue("$limit",search==null?100:5);
        using var rows=q.ExecuteReader();
        var result=new List<HandoffNote>();
        while(rows.Read())result.Add(new(rows.GetString(0)=="*"?"global":"project",rows.GetString(1),rows.GetString(2),rows.GetString(3),rows.GetInt64(4),rows.GetString(5)));
        return result;
    }

    public string? EditNotes(string project,string source,HandoffEdit[]? edits)
    {
        if(edits==null || edits.Length==0)return null;
        if(edits.Length>12)return "한 번에 수정할 수 있는 노트는 최대 12개입니다.";
        using var tx=db.BeginTransaction();
        foreach(var e in edits)
        {
            if(e==null || e.Scope is not ("project" or "global") || e.Op is not ("upsert" or "delete") ||
                e.Id==null || !Regex.IsMatch(e.Id,@"\A[\p{L}\p{Nd}_-]{1,64}\z") ||
                e.Op=="upsert" && (string.IsNullOrWhiteSpace(e.Text) || e.Text.Length>500))return "노트 형식 오류: scope, id, op, 500자 이내 text를 확인하세요.";
            string scope=e.Scope=="global"?"*":ProjectKey(project);
            using var q=db.CreateCommand();q.Transaction=tx;
            q.Parameters.AddWithValue("$s",scope);q.Parameters.AddWithValue("$id",e.Id);
            q.CommandText="SELECT version FROM handoff_notes WHERE scope=$s AND id=$id";
            string? version=q.ExecuteScalar() as string;
            if(version!=e.Version || (version==null && e.Op=="delete"))
                return $"노트 {e.Id}의 버전이 달라졌습니다. 노트 검색으로 최신 내용을 확인한 뒤 다시 판단하세요.";
            q.CommandText="DELETE FROM handoff_notes WHERE scope=$s AND id=$id";
            q.ExecuteNonQuery();
            if(e.Op=="delete")continue;
            q.Parameters.AddWithValue("$cut",Cutoff);
            q.CommandText="SELECT count(*) FROM handoff_notes WHERE scope=$s AND updated >= $cut";
            if(Convert.ToInt32(q.ExecuteScalar())>=(e.Scope=="global"?4:8))
                return "활성 노트 상한입니다. 기존 항목을 통합하거나 덜 중요한 항목을 먼저 삭제하세요.";
            q.CommandText="INSERT INTO handoff_notes VALUES($s,$id,$body,$version,$time,$source)";
            q.Parameters.AddWithValue("$body",e.Text!.Trim());q.Parameters.AddWithValue("$version",Guid.NewGuid().ToString("N"));
            q.Parameters.AddWithValue("$time",DateTimeOffset.UtcNow.ToUnixTimeSeconds());q.Parameters.AddWithValue("$source",source);
            q.ExecuteNonQuery();
            q.CommandText="DELETE FROM handoff_notes WHERE scope=$s AND id IN (SELECT id FROM handoff_notes WHERE scope=$s ORDER BY updated DESC,rowid DESC LIMIT -1 OFFSET 48)";
            q.ExecuteNonQuery();
        }
        tx.Commit();return null;
    }
    internal static string NoteDelta(List<HandoffNote> notes,Dictionary<string,string> seen)
    {
        var now=notes.ToDictionary(n=>n.Scope+"/"+n.Id,n=>n.Version);
        var changed=notes.Where(n=>seen.GetValueOrDefault(n.Scope+"/"+n.Id)!=n.Version).ToArray();
        var removed=seen.Keys.Except(now.Keys).ToArray();
        seen.Clear();foreach(var pair in now)seen.Add(pair.Key,pair.Value);
        return changed.Length+removed.Length==0?"":"\n인계 노트 변경 (참고 관찰, 현재 상태로 재판단): "+
            FormatNotes(new{changed,removed})+"\n";
    }
}
