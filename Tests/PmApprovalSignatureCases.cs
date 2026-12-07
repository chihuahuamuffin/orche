using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class PmApprovalSignatureCases
{
    public static void Verify(string root)
    {
        if(PmCombinedApproval.Parse("퍼포스 조회 허용할거고 이후로는 자동 승인해.") is not {Perforce:true} ||
            PmCombinedApproval.Parse("퍼포스 조회 허용할거고 이후로는 자동 승인해?")!=null)throw new Exception("combined intent");
        string prefix="p4 -p example:1666 -u tester -c workspace ";
        WorkerPermission P4(string cmd)=>new("worker","명령 실행",root,new JsonObject {["command"]=cmd}.ToJsonString(),"이번 요청");
        var source=P4(prefix+"where Assets/A.cs");
        var p4Rule=new PmApprovalRule("rule","읽기 전용 조회",root,null){PerforceRead=PmPerforceRead.From(source)??throw new Exception("P4 query classification")};
        var wrapped="\""+Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe")+"\" -Command '"+prefix+"filelog -m 3 Assets/B.cs'";
        if(!p4Rule.Applies(root,P4(wrapped)) || new[]{prefix+"submit",prefix+"where A; p4 edit A",prefix+"print -o A //depot/A",prefix.Replace("workspace","different")+"where A",prefix.Replace("example","other")+"where A"}.Any(cmd=>p4Rule.Applies(root,P4(cmd))))throw new Exception("P4 read authority mismatch");
        var change = new JsonObject { ["path"]="src/a.cs", ["kind"]=new JsonObject { ["type"]="update" }, ["diff"]="-a\n+b" };
        var payload = new JsonObject { ["changes"]=new JsonArray(change), ["startedAtMs"]=123 };
        WorkerPermission Request() => new("worker","파일 변경",root,payload.ToJsonString(),"edit");
        var signature=PmApprovalRule.Signature(Request()) ?? throw new Exception("native file change was not eligible");
        var rule=new PmApprovalRule("test","selected example",root,signature);
        var projectRule=new PmApprovalRule("default",PmApprovalRule.ProjectDefaultInstruction,root,null){IsProjectDefault=true};
        var readGrant=new WorkerPermission("worker","추가 권한",root,new JsonObject {
            ["permissions"]=new JsonObject {["fileSystem"]=new JsonObject {["read"]=new JsonArray(root)}}
        }.ToJsonString(),"현재 턴");
        if(!projectRule.Applies(root,Request()) || !projectRule.Applies(root,P4("git status")) ||
            !projectRule.Applies(root,readGrant) || projectRule.Applies(root+"-other",readGrant) ||
            projectRule.Applies(root,readGrant with {Details="{}"}))throw new Exception("project default scope");
        projectRule.Enabled=false;
        if(projectRule.Applies(root,Request()))throw new Exception("disabled project approval delegation");
        payload["startedAtMs"]=456;
        if(!rule.Applies(root,Request()))throw new Exception("request time changed the approval scope");
        change["kind"]!["move_path"]="src/b.cs";
        if(rule.Applies(root,Request()))throw new Exception("rename destination was ignored");
        ((JsonArray)payload["changes"]!).Add(new JsonObject());
        if(PmApprovalRule.Signature(Request())!=null)throw new Exception("partial change list accepted");
        Console.WriteLine("PASS PM native file change signatures and exact approval scope");
    }
}
