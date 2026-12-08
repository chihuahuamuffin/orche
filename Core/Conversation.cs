using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace LocalWorkbench.Core;

public sealed record Attachment(string Name, string Path, string Mime)
{
    public bool IsImage => Mime.StartsWith("image/", StringComparison.Ordinal);
}

public sealed record ChatRecipient(string Role,string ChatId,string Title,string? WorkerId=null)
{
    public string Prefix => Role=="프로젝트 PM"?"@프로젝트 PM":"@"+Role+"("+Title+")";
}

public sealed record ReportPreview(string? Summary, string? Question);

public sealed record ChatLine(string Author, string Kind, string Text, string? SessionId = null,
    Attachment[]? Files = null, string? Assignment = null)
{
    public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsResume { get; init; }
    public ChangeSet? Changes { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReportPreview? Notification { get; init; }
    public ReviewCheck[]? Checks { get; init; }
    public ModelChoice? Model { get; init; }
    public string? WorkAction { get; init; }
    public WorkerRun[]? Workers { get; init; }
    public string? AssignedWorkerId { get; init; }
    public string? WorkerId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? PmSessionIds {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PmSourceTitle {get;init;}
    public string? ApprovalReason {get;init;}
    public string? PmActorRole {get;init;}
    public WorkerPermission? PmOriginalRequest {get;init;}
    public string? PmSourceMessageKey {get;init;}
    public string? PmReplyTo {get;init;}
    public string? PmEventKey {get;init;}
    public bool PmUnread {get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceRead {get;set;}
    public DateTimeOffset? ReportUpdatedAt {get;init;}
    [System.Text.Json.Serialization.JsonIgnore]
    public string NavigationKey=>PmEventKey??("message/"+Time.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public bool PmAttention {get;init;}
    public bool PmApprovalPending {get;init;}
    public ChatRecipient? Recipient {get;init;}
    public string? WorkerTitle { get; init; }
    public WorkerEffortRule[]? EffortRules { get; set; }
    public string? BatchId { get; init; }
    public RunLedger? Run { get; set; }
    public string? InputId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<CoordinatorProgress>? ProgressNotes { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRequest=>Kind=="요청" && (Author=="나" || PmActorRole=="프로젝트 PM");
    public string? RunId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsReviewReport => Kind=="작업 보고" && (WorkAction=="review" || (WorkAction==null && Author=="검증 Astra"));
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEditAssignment => Kind.StartsWith("위임",StringComparison.Ordinal) && (WorkAction=="edit" || (WorkAction==null && Kind=="위임 · 구현 Astra"));
}

public sealed record ReviewCheck(string Criterion, string Status, string Evidence)
{
    public static List<ReviewCheck> Latest(IEnumerable<ChatLine> reports)
    {
        var latest=new Dictionary<string,ReviewCheck>(StringComparer.OrdinalIgnoreCase);
        var batches=reports.Select((r,i)=>(r,key:r.BatchId??"legacy/"+i)).GroupBy(x=>x.key);
        foreach(var batch in batches)
            foreach(var checks in batch.SelectMany(x=>x.r.Checks??[]).GroupBy(c=>c.Criterion.Trim(),StringComparer.OrdinalIgnoreCase))
                latest[checks.Key]=checks.OrderBy(c=>c.Status switch{"fail"=>0,"unverified"=>1,_=>2}).First();
        return latest.Values.ToList();
    }
}
public sealed record FileChange(string Path, string Kind, string Patch, int? Added = null, int? Removed = null);
public sealed record ChangeSet(string State, List<FileChange> Files, string? Note = null, int? Total = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int FileCount => Total ?? Files.Count;
}

public sealed class Conversation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Project { get; set; } = "";
    public bool AutomaticRecoveryUsed {get;set;}
    public string? PmRunKey {get;set;}

    public bool MentionsUser(ChatLine line)
    {
        if(line.PmAttention)return true;
        if(line.Recipient!=null)return line.Recipient.Role=="사용자";
        if(line.Author=="나" || TranscriptPresentation.IsWorkerReport(line))return false;
        if(line.Kind is "작업 완료" or "일회성 진척 보고" or "PM 점검 보고" or "PM 확인 필요" or "권한 확인 필요")return true;
        if(line.PmEventKey!=null)return false;
        if(TranscriptPresentation.IsCoordinatorOutcome(line) || line.Kind=="진행 중 답변")
        {
            for(int i=Messages.IndexOf(line)-1;i>=0;i--)
                if(Messages[i].IsRequest || Messages[i].InputId!=null)return Messages[i].PmActorRole!="프로젝트 PM";
            return true;
        }
        return false;
    }

    public (string Chat,string Report) ReportIdentity(ChatLine line)=>
        Board!=null && line.PmSessionIds is [var child] && line.PmSourceMessageKey is {} key
            ? (child,key) : (Id,line.PmSourceMessageKey??line.NavigationKey);

    public static (bool Unread,int Mentions) UnreadAttention(IEnumerable<Conversation> chats)
    {
        var keys=new HashSet<(string,string)>();
        bool unread=false;
        foreach(var chat in chats.Where(c=>c.UnreadResultTag!=null))
        {
            unread=true;
            foreach(var line in chat.Messages.Where(m=>m.PmUnread && chat.MentionsUser(m)))
                keys.Add(chat.ReportIdentity(line));
        }
        return (unread,keys.Count);
    }

    public ChatLine[] ReadReportsFrom(string childId,IEnumerable<ChatLine> seen)
    {
        var keys=new HashSet<string>();
        foreach(var line in seen){line.SourceRead=true;keys.Add(line.PmSourceMessageKey??line.NavigationKey);}
        var mirrors=Messages.Where(m=>m.PmUnread && m.PmSessionIds?.Contains(childId)==true &&
            m.PmSourceMessageKey!=null && keys.Contains(m.PmSourceMessageKey)).ToArray();
        foreach(var mirror in mirrors)mirror.PmUnread=false;
        if(mirrors.Length>0 && !Messages.Any(m=>m.PmUnread))UnreadResultTag=null;
        return mirrors;
    }
    public ProjectBoard? Board { get; set; }
    public string? ReconnectedFrom { get; set; }
    public string Title { get; set; } = "새 대화";
    public bool Archived {get;set;}
    public bool Pinned {get;set;}
    public bool TitleManuallySet { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public long DraftRevision { get; set; }
    public string? SuggestedQuestion { get; set; }
    public string Status { get; set; } = "대기";
    public string? UnreadResultTag { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Dictionary<string,string> HandoffVersions { get; set; }=new();
    public string? HandoffLeader { get; set; }
    public string? CoordinatorSessionProvider { get; set; }
    public string? NeonSession { get; set; }
    public bool RestoreCoordinatorDefault { get; set; }
    public ModelChoice Coordinator { get; set; } = ModelChoice.DefaultCoordinator;
    public ModelChoice Worker { get; set; } = ModelChoice.DefaultWorker;
    public bool UseProviderWorkerDefault { get; set; }
    public List<ChatLine> Messages { get; set; } = [];
    public List<Attachment> DraftFiles { get; set; } = [];
    public bool AllowFileEdits { get; set; } = true;
    public ChatRecipient? DraftRecipient {get;set;}
    public string Draft { get; set; } = "";

    internal void PrepareReconnectedWorkspace()
    {
        string? previous=ReconnectedFrom;
        if(previous==null)return;
        ReconnectedFrom=null;
        if(StringComparer.OrdinalIgnoreCase.Equals(previous,Project))return;
        foreach(var run in Messages.Select(m=>m.Run).OfType<RunLedger>().Where(run=>!run.Closed))
        {
            if(run.Changelist is int cl)run.Amendments.Add($"이전 작업 폴더 {previous}의 Perforce CL {cl}");
            run.Changelist=null;
            run.Invalidate();
        }
    }

    public void EndOpenWorkers(string status,string reason)
    {
        foreach(var message in Messages)
        {
            foreach(var job in (message.Workers??[]).Concat(message.Run?.Attempts??[]))
                if(job.Status is "대기" or "실행 중"){job.Status=status;job.Detail=reason;}
            if(message.Changes is {State:"pending"})message.Changes=new("unavailable",[],reason);
        }
    }
}

public sealed partial class ConversationStore : IDisposable
{
    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "NeonAstraWorkbench");
    private readonly SqliteConnection db;
    public string DirectoryPath { get; }
    public ConversationStore(string location)
    {
        DirectoryPath = Path.GetFullPath(location);
        Directory.CreateDirectory(DirectoryPath);
        db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(DirectoryPath, "workbench.db") }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS worker_cases(project TEXT,run TEXT,worker TEXT,signature TEXT,decision TEXT,alternative TEXT,strategy TEXT,clicks INTEGER,outcome TEXT,verification TEXT,updated INTEGER,PRIMARY KEY(project,run,worker,signature));
            CREATE INDEX IF NOT EXISTS worker_case_lookup ON worker_cases(signature,updated);
            CREATE TABLE IF NOT EXISTS handoff_notes(scope TEXT NOT NULL,id TEXT NOT NULL,body TEXT NOT NULL,version TEXT NOT NULL,updated INTEGER NOT NULL,source TEXT NOT NULL,PRIMARY KEY(scope,id));
            CREATE TABLE IF NOT EXISTS chats(id TEXT PRIMARY KEY, updated TEXT NOT NULL, document TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ui_preferences(key TEXT PRIMARY KEY, value REAL NOT NULL);
            CREATE TABLE IF NOT EXISTS quota_snapshots(provider TEXT PRIMARY KEY, document TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
    }
    public double? LoadSidebarWidth()
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT value FROM ui_preferences WHERE key='sidebar_width'";
        return cmd.ExecuteScalar() is double width && double.IsFinite(width)?width:null;
    }
    public QuotaSnapshot? LoadQuota(QuotaProvider provider)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT document FROM quota_snapshots WHERE provider=$provider";
        cmd.Parameters.AddWithValue("$provider",provider.ToString());
        if(cmd.ExecuteScalar() is not string doc)return null;
        try
        {
            var saved=JsonSerializer.Deserialize<QuotaSnapshot>(doc);
            return saved?.Groups is {Length:>0} && saved.Groups.All(g=>g?.Name is {Length:>0} &&
                g.Windows is {Length:>0} && g.Windows.All(w=>w!=null && w.Period is {Length:>0} &&
                    w.RemainingPercent is >=0 and <=100))?saved:null;
        }
        catch(JsonException){return null;}
    }
    public void SaveQuota(QuotaProvider provider,QuotaSnapshot snapshot)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT INTO quota_snapshots VALUES ($provider,$doc) ON CONFLICT(provider) DO UPDATE SET document=excluded.document";
        cmd.Parameters.AddWithValue("$provider",provider.ToString());
        cmd.Parameters.AddWithValue("$doc",JsonSerializer.Serialize(snapshot));
        cmd.ExecuteNonQuery();
    }
    public void SaveSidebarWidth(double width)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT INTO ui_preferences(key,value) VALUES ('sidebar_width',$width) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        cmd.Parameters.AddWithValue("$width",width);
        cmd.ExecuteNonQuery();
    }
    public List<Conversation> Load()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT document,updated FROM chats ORDER BY updated DESC";
        using var rows = cmd.ExecuteReader();
        var result = new List<Conversation>();
        while (rows.Read())
        {
            var chat=JsonSerializer.Deserialize<Conversation>(rows.GetString(0))!;
            if(chat.CreatedAt==default && DateTimeOffset.TryParse(rows.GetString(1),out var created)) chat.CreatedAt=created;
            result.Add(chat);
        }
        return result;
    }
    public void Save(Conversation chat)
    {
        if(chat.CreatedAt==default)chat.CreatedAt=DateTimeOffset.Now;
        using var cmd=db.CreateCommand();
        cmd.CommandText = "INSERT INTO chats VALUES ($id,$time,$doc) ON CONFLICT(id) DO UPDATE SET updated=excluded.updated, document=excluded.document";
        cmd.Parameters.AddWithValue("$id",chat.Id);
        cmd.Parameters.AddWithValue("$time",DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$doc",JsonSerializer.Serialize(chat));
        cmd.ExecuteNonQuery();
    }
    public int ReconnectProject(IReadOnlyList<Conversation> chats,string project,string destination)
    {
        destination=Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if(!Directory.Exists(destination))throw new DirectoryNotFoundException(destination);
        if(StringComparer.OrdinalIgnoreCase.Equals(project,destination))return 0;
        var affected=chats.Where(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Project,project)).ToArray();
        using var transaction=db.BeginTransaction();
        using var cmd=db.CreateCommand();
        cmd.Transaction=transaction;
        cmd.CommandText="""
            UPDATE chats SET document=json_set(document,
                '$.ReconnectedFrom',coalesce(json_extract(document,'$.ReconnectedFrom'),json_extract(document,'$.Project')),
                '$.Project',$path) WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$path",destination);
        var id=cmd.Parameters.Add("$id",SqliteType.Text);
        foreach(var chat in affected)
        {
            id.Value=chat.Id;
            if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("다시 연결할 대화 기록을 찾을 수 없습니다.");
        }
        // Relinking into an existing project keeps both histories and one active PM board.
        var sourceManager=affected.FirstOrDefault(c=>c.Board!=null);
        var targetManager=chats.FirstOrDefault(c=>c.Board!=null && StringComparer.OrdinalIgnoreCase.Equals(c.Project,destination));
        ProjectBoard? merged=null;
        if(sourceManager!=null && targetManager!=null)
        {
            var watch=JsonSerializer.Deserialize<PmWatch>(JsonSerializer.Serialize(targetManager.Board!.Watch))!;
            watch.ApprovalRules.AddRange(sourceManager.Board!.Watch.ApprovalRules.Select(r=>r with {Enabled=false}));
            watch.ApprovalHistory.AddRange(sourceManager.Board.Watch.ApprovalHistory);
            watch.Reports.AddRange(sourceManager.Board!.Watch.Reports);
            watch.Duties.AddRange(sourceManager.Board!.Watch.Duties);
            foreach(var pair in sourceManager.Board.Watch.Incidents)watch.Incidents.TryAdd(pair.Key,pair.Value);
            merged=new(){Watch=watch,Tasks=[..targetManager.Board.Tasks,..sourceManager.Board.Tasks]};
            using var boards=db.CreateCommand();
            boards.Transaction=transaction;
            boards.CommandText="UPDATE chats SET document=json_set(document,'$.Board',json($board)) WHERE id=$manager";
            var board=boards.Parameters.Add("$board",SqliteType.Text);
            var manager=boards.Parameters.Add("$manager",SqliteType.Text);
            foreach(var (owner,value) in new[]{(sourceManager,"null"),(targetManager,JsonSerializer.Serialize(merged))})
            {
                manager.Value=owner.Id;board.Value=value;
                if(boards.ExecuteNonQuery()!=1)throw new InvalidOperationException("프로젝트 PM 기록을 찾을 수 없습니다.");
            }
        }
        transaction.Commit();
        if(merged!=null){sourceManager!.Board=null;targetManager!.Board=merged;}
        foreach(var chat in affected)
        {
            chat.ReconnectedFrom??=chat.Project;
            chat.Project=destination;
        }
        return affected.Length;
    }
    public void Dispose() => db.Dispose();
}
