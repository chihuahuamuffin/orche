using LocalWorkbench.Core;
using Microsoft.Data.Sqlite;

internal static class HandoffCases
{
    internal static void Verify(string root)
    {
        var dir=Path.Combine(root,"handoff");
        using var a=new ConversationStore(dir); using var b=new ConversationStore(dir);
        string p=Path.Combine(root,"one"),other=Path.Combine(root,"two");
        void Check(bool ok){if(!ok)throw new Exception("Handoff note invariant failed");}
        HandoffEdit Put(string scope,string id,string text,string? v=null)=>new(scope,id,"upsert",v,text);
        Check(a.EditNotes(p,"chat",[Put("project","lock","점유자 미확인"),Put("global","tool","observed")])==null);
        var seen=new Dictionary<string,string>();
        Check(ConversationStore.NoteDelta(a.Notes(p),seen).Contains("lock"));
        Check(ConversationStore.NoteDelta(a.Notes(p),seen)=="");
        Check(b.Notes(other).Single().Id=="tool");
        var original=b.Notes(p).Single(n=>n.Id=="lock");
        Check(b.EditNotes(p,"next",[Put("project","lock","앱 점유 확인",original.Version)])==null);
        Check(a.EditNotes(p,"stale",[Put("project","extra","rolled back"),new("project","lock","delete",original.Version)])!=null);
        Check(!a.Notes(p).Any(n=>n.Id=="extra"));
        var delta=ConversationStore.NoteDelta(a.Notes(p),seen);
        Check(delta.Contains("lock") && !delta.Contains("observed"));
        using var db=new SqliteConnection("Data Source="+Path.Combine(dir,"workbench.db"));db.Open();
        using var cmd=db.CreateCommand();cmd.CommandText="UPDATE handoff_notes SET updated=0 WHERE id='lock'";cmd.ExecuteNonQuery();
        Check(!a.Notes(p).Any(n=>n.Id=="lock") && b.Notes(p,"점유").Single().Updated==0);
        Check(ConversationStore.NoteDelta(a.Notes(p),seen).Contains("project/lock"));
        var archived=b.Notes(p,"점유").Single();
        Check(b.EditNotes(p,"chat",[new("project","lock","delete",archived.Version)])==null && a.Notes(p,"점유").Count==0);
        Check(a.EditNotes(p,"x",Enumerable.Range(0,8).Select(i=>Put("project","item"+i,"observed")).ToArray())==null);
        Check(a.EditNotes(p,"x",[Put("project","excess","overflow")])!=null);
        Console.WriteLine("PASS handoff scope, delta, atomic version conflicts, expiry, search, deletion and limits");
    }
}
