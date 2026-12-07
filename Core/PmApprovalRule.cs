using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

public sealed record PmApprovalRule(string Id,string Instruction,string Project,string? Example)
{
    public bool IsProjectDefault {get;init;}
    public const string ProjectDefaultInstruction="이 프로젝트의 사용자 목표 달성에 필요한 승인 요청을 대신 판단하세요. 명령 실행, 파일 변경, 추가 권한의 실제 대상과 영향을 확인해 범위가 제한적이고 복구 가능한 요청은 승인하세요. 범위가 불명확하면 대안을 확인하고, 영향이 크거나 사용자 결정이 필요하면 물어보세요.";
    public PmPerforceRead? PerforceRead {get;init;}
    public bool Enabled {get;set;}=true;
    public bool Applies(string project,WorkerPermission request)=>Enabled &&
        StringComparer.OrdinalIgnoreCase.Equals(Project,project) && Signature(request) is {} signature &&
        (PerforceRead==null || PerforceRead==PmPerforceRead.From(request)) &&
        (Example==null || Example==signature || MatchesLegacyTimestamp(Example,signature));

    private static bool MatchesLegacyTimestamp(string example,string current)
    {
        if(!example.Contains("\"startedAtMs\"",StringComparison.Ordinal))return false;
        try
        {
            if(JsonNode.Parse(example) is not JsonArray {Count:4} previous ||
                previous[3] is not JsonObject details || !details.Remove("startedAtMs"))return false;
            return JsonNode.DeepEquals(previous,JsonNode.Parse(current));
        }
        catch(System.Text.Json.JsonException){return false;}
    }

    private static bool HasFileChanges(JsonNode? changes)
    {
        if(changes is JsonObject legacy)return legacy.Count>0 && legacy.All(p=>!string.IsNullOrWhiteSpace(p.Key) && p.Value is JsonObject);
        if(changes is not JsonArray {Count:>0} files)return false;
        return files.All(f=>f is JsonObject entry && entry["path"] is JsonValue path &&
            path.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name) &&
            entry["kind"] is JsonObject kind && kind["type"] is JsonValue operation &&
            operation.TryGetValue<string>(out var type) && type is "add" or "update" or "delete" &&
            entry["diff"] is JsonValue diff && diff.TryGetValue<string>(out _));
    }

    public static string Describe(string signature)
    {
        var fields=JsonNode.Parse(signature)![3]!;
        return fields["command"]?.ToString()??fields.ToJsonString(new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
    }

    // Keep every provider field that can change the granted authority, including cwd and grantRoot.
    public static string? Signature(WorkerPermission request)
    {
        if(string.IsNullOrWhiteSpace(request.Directory) || !Path.IsPathFullyQualified(request.Directory))return null;
        try
        {
            if(JsonNode.Parse(request.Details) is not JsonObject data || data.Count==0)return null;
            foreach(var key in new[]{"threadId","turnId","itemId","approvalId","startedAtMs"})data.Remove(key);
            if(data["grantRoot"]!=null || data["networkApprovalContext"]!=null)return null;
            var permissions=data["permissions"]??data["additionalPermissions"];
            if(permissions!=null && (permissions is not JsonObject grants ||
                grants.Any(g=>g.Key!="fileSystem" && g.Value!=null) || grants["fileSystem"] is not JsonObject fs || fs.Count==0))return null;
            if(request.Kind switch {
                "명령 실행"=>data["command"] is not JsonValue command || !command.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value),
                "추가 권한"=>permissions==null,
                "파일 변경"=>!HasFileChanges(data["changes"]),
                _=>true})return null;
            var canonical=new JsonObject();
            foreach(var field in data.OrderBy(p=>p.Key,StringComparer.Ordinal))canonical[field.Key]=field.Value?.DeepClone();
            return new JsonArray(request.Kind,request.Directory,request.Scope,canonical).ToJsonString();
        }
        catch(System.Text.Json.JsonException){return null;}
    }
}

public sealed record PmApprovalLog(DateTimeOffset Time,string Session,string Kind,string Directory,string Scope,string Request,string Rule,string Reason);
