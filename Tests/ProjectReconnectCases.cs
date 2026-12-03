using LocalWorkbench.Core;
using Microsoft.Data.Sqlite;
using System.Text.Json;

internal static class ProjectReconnectCases
{
    public static void Verify(string root)
    {
        string source=Path.Combine(root,"missing-old-folder");
        string destination=Directory.CreateDirectory(Path.Combine(root,"팀's project")).FullName;
        using var store=new ConversationStore(Path.Combine(root,"reconnect-state"));
        var openRun=new RunLedger {Changelist=42,Evidence=[new("test","pass","old evidence","old hash","worker",null)]};
        var closedRun=new RunLedger {Changelist=41,Closed=true};
        var first=new Conversation {Project=source,NeonSession="coordinator-1",Messages=[
            new("나","요청","완료한 요청"){Run=closedRun},new("나","요청","기록"){Run=openRun}]};
        var second=new Conversation {Project=source.ToUpperInvariant(),Draft="작성 중",
            DraftFiles=[new("a.txt",Path.Combine(root,"a.txt"),"text/plain")]};
        var existing=new Conversation {Project=destination,Title="이미 연결된 대화"};
        var other=new Conversation {Project=source+"-other"};
        Conversation[] chats=[first,second,existing,other];
        foreach(var chat in chats)store.Save(chat);
        var expected=chats.ToDictionary(c=>c.Id,c=>JsonSerializer.SerializeToNode(c)!);

        // The first write must roll back if a later chat cannot be updated.
        using var connection=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=Path.Combine(store.DirectoryPath,"workbench.db") }.ToString());
        connection.Open();
        using var command=connection.CreateCommand();
        command.CommandText=$"CREATE TRIGGER fail_update BEFORE UPDATE ON chats WHEN OLD.id='{second.Id}' BEGIN SELECT RAISE(ABORT,'interrupted'); END";
        command.ExecuteNonQuery();
        try { store.ReconnectProject(chats,source,destination); throw new Exception("Expected failed update"); }
        catch(SqliteException) { }
        if(chats.Concat(store.Load()).Any(c=>c.Project!=expected[c.Id]["Project"]!.GetValue<string>()))
            throw new Exception("Failed reconnect partially changed a project");
        command.CommandText="DROP TRIGGER fail_update";
        command.ExecuteNonQuery();

        if(store.ReconnectProject(chats,source,destination+Path.DirectorySeparatorChar)!=2)
            throw new Exception("Incorrect affected conversation count");
        foreach(var chat in new[]{first,second})
        {
            expected[chat.Id]["ReconnectedFrom"]=expected[chat.Id]["Project"]!.GetValue<string>();
            expected[chat.Id]["Project"]=destination;
        }
        var reloaded=store.Load();
        if(reloaded.Count!=chats.Length || chats.Concat(reloaded).Any(c=>
            !System.Text.Json.Nodes.JsonNode.DeepEquals(expected[c.Id],JsonSerializer.SerializeToNode(c))))
            throw new Exception("Conversation state was lost while reconnecting");
        if(store.ReconnectProject(chats,destination,destination)!=0)
            throw new Exception("Reconnecting the same folder should be a no-op");
        var resumed=reloaded.Single(c=>c.Id==first.Id);
        resumed.PrepareReconnectedWorkspace();
        var resumedRun=resumed.Messages[1].Run!;
        if(resumedRun.Changelist!=null || resumedRun.Evidence.Count!=0 || !resumedRun.NeedsReview ||
            !resumedRun.Amendments.Single().Contains("CL 42") || resumed.Messages[0].Run!.Changelist!=41)
            throw new Exception("Resumed work reused evidence or a Perforce changelist from the previous workspace");
        Console.WriteLine("PASS project reconnect preserves all chats, drafts and sessions, supports moved folders and rolls back on failure");
    }
}
