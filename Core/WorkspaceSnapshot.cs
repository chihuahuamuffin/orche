using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;

namespace LocalWorkbench.Core;

// Compare the working files themselves, including untracked files and existing local edits.
// The baseline is private to one request and is never written to the user's project.
public sealed class WorkspaceSnapshot
{
    private sealed record Entry(long Bytes, long Stamp, byte[]? Hash, string? Body);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> Infrastructure = new(Names) { ".git", ".hg", ".svn", ".vs", "node_modules" };
    private static readonly HashSet<string> UnityCache = new(Names) { "Library", "Temp", "Logs", "obj" };
    internal static bool IsUnityProject(string root) => Directory.Exists(Path.Combine(root,"Assets")) && Directory.Exists(Path.Combine(root,"ProjectSettings"));
    internal static bool IsUnityCache(string name) => UnityCache.Contains(name);
    private static readonly HashSet<string> SourceTypes=new(Names){
        ".cs",".cpp",".c",".h",".hpp",".py",".js",".ts",".jsx",".tsx",".xaml",".xml",".json",".md",".txt",
        ".yaml",".yml",".csproj",".props",".targets",".shader",".hlsl",".uxml",".uss",".lua",".java",".kt",".rs",".go",".ps1"};
    private readonly Dictionary<string,Entry> entries = new(Names);
    private readonly HashSet<string> inaccessible = new(Names);
    private readonly HashSet<string> sampled = new(Names);
    private bool enumerationStopped;
    private long retained;
    private const long TextBudget = 64L*1024*1024;
    private const int FileLimit = 120_000;
    private const int TextLimit = 512*1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false,true);
    private static readonly Encoding Korean = GetKoreanEncoding();
    private static Encoding GetKoreanEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(949,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    }

    public static Task<WorkspaceSnapshot> CaptureAsync(string root,CancellationToken token) =>
        Task.Run(()=>Capture(Path.GetFullPath(root),token),token);

    // Capture each assigned file just before it first enters this request, including absent files.
    internal Task IncludeAsync(string root,IEnumerable<string> paths,CancellationToken token)
    {
        var names=paths.ToArray();
        return Task.Run(()=>
        {
            foreach(string name in names)
            {
                token.ThrowIfCancellationRequested();
                string file=ProjectWorkspace.Resolve(root,name);
                string key=Path.GetRelativePath(root,file);
                if(!sampled.Add(key))continue;
                try { entries[key]=Read(new FileInfo(file)); }
                catch(FileNotFoundException){}
                catch(DirectoryNotFoundException){}
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){inaccessible.Add(key);}
            }
        },token);
    }
    internal async Task<ChangeSet> CompareCurrent(string root,CancellationToken token)
    {
        var current=new WorkspaceSnapshot();
        await current.IncludeAsync(root,sampled,token);
        return Compare(current);
    }

    private static WorkspaceSnapshot Capture(string root,CancellationToken token)
    {
        var result=new WorkspaceSnapshot();
        var timer=Stopwatch.StartNew();
        bool unity=IsUnityProject(root);
        var dirs=new Stack<DirectoryInfo>();
        dirs.Push(new DirectoryInfo(root));
        while(dirs.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach(var item in dir.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    string relative=Path.GetRelativePath(root,item.FullName);
                    if(result.entries.Count>=FileLimit || timer.Elapsed.TotalSeconds>=35){result.enumerationStopped=true;return result;}
                    if(item.Attributes.HasFlag(FileAttributes.ReparsePoint)){result.inaccessible.Add(relative);continue;}
                    if(item is DirectoryInfo child)
                    {
                        if(!Infrastructure.Contains(child.Name) && !(unity && dir.FullName==root && UnityCache.Contains(child.Name))) dirs.Push(child);
                        continue;
                    }
                    if(item is not FileInfo file)continue;
                    try {result.entries[relative]=result.Read(file);}
                    catch(Exception e) when(e is IOException or UnauthorizedAccessException){result.inaccessible.Add(relative);}
                }
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException){result.inaccessible.Add(Path.GetRelativePath(root,dir.FullName));}
        }
        return result;
    }
    private Entry Read(FileInfo file)
    {
        var size=file.Length;
        var stamp=file.LastWriteTimeUtc.Ticks;
        if(size>TextLimit)return new(size,stamp,null,null);
        using var input=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        byte[] bytes=new byte[(int)size];
        input.ReadExactly(bytes);
        if(input.ReadByte()!=-1)throw new IOException("파일 크기가 바뀌었습니다.");
        var hash=SHA256.HashData(bytes);
        bool source=SourceTypes.Contains(file.Extension);
        var body=retained+size*2<=(source?TextBudget:TextBudget/4)?Decode(bytes,source):null;
        if(body!=null)retained+=body.Length*2L;
        return new(size,stamp,hash,body);
    }
    private static string? Decode(byte[] bytes,bool source)
    {
        try
        {
            if(bytes.AsSpan().StartsWith(Encoding.Unicode.GetPreamble()))return Encoding.Unicode.GetString(bytes,2,bytes.Length-2);
            if(bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.GetPreamble()))return Encoding.BigEndianUnicode.GetString(bytes,2,bytes.Length-2);
            if(bytes.Any(b=>b==0 || b<8))return null;
            return StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch(DecoderFallbackException)
        {
            if(source){try{return Korean.GetString(bytes);}catch(DecoderFallbackException){}}
            return null;
        }
    }
    private bool CouldBeMissing(string path)
    {
        if(enumerationStopped || inaccessible.Contains("."))return true;
        for(string? p=path;!string.IsNullOrEmpty(p);p=Path.GetDirectoryName(p))
            if(inaccessible.Contains(p))return true;
        return false;
    }
    public ChangeSet Compare(WorkspaceSnapshot after)
    {
        var files=new List<FileChange>();
        var notes=new List<string>();
        if(enumerationStopped || after.enumerationStopped || inaccessible.Count+after.inaccessible.Count>0)
            notes.Add("일부 경로는 읽을 수 없거나 수집 범위를 벗어나 제외했습니다.");
        int total=0, remainingChars=240_000;
        foreach(var name in entries.Keys.Union(after.entries.Keys,Names).Order(Names))
        {
            entries.TryGetValue(name,out var a);
            after.entries.TryGetValue(name,out var b);
            if((a==null && CouldBeMissing(name)) || (b==null && after.CouldBeMissing(name)))continue;
            if(a!=null && b!=null && (a.Hash!=null && b.Hash!=null
                ? a.Hash.AsSpan().SequenceEqual(b.Hash) : a.Bytes==b.Bytes && a.Stamp==b.Stamp))continue;
            total++;
            if(files.Count>=300)continue;
            string kind=a==null?"추가":b==null?"삭제":"수정";
            FileChange change;
            if((a!=null && a.Body==null) || (b!=null && b.Body==null))
                change=new(name,kind,$"본문 비교 제외 · {a?.Bytes??0:N0} → {b?.Bytes??0:N0} 바이트");
            else if(remainingChars<=0)change=new(name,kind,"요청별 본문 표시 한도에 도달했습니다.");
            else
                change=LineDiff.Build(name,kind,a?.Body??"",b?.Body??"",Math.Min(24_000,remainingChars));
            remainingChars-=change.Patch.Length;
            files.Add(change);
        }
        if(total>files.Count)notes.Add($"변경 {total}개 중 처음 {files.Count}개 파일을 표시합니다.");
        return new("captured",files,string.Join(" ",notes),total);
    }
}
