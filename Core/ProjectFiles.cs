namespace LocalWorkbench.Core;

public static class ProjectFiles
{
    private static readonly HashSet<string> Ignored=new(StringComparer.OrdinalIgnoreCase){
        ".git",".vs",".idea","node_modules","Library","Temp","obj","bin","Logs","DerivedDataCache","Intermediate","Binaries","BuildCache","UserSettings"};
    internal static Task<ToolResult> Git(string project,string[] args,CancellationToken ct)=>
        ProjectWorkspace.Command(project,"git",["--literal-pathspecs",..args],ct);
    public static async Task<string[]> Find(string project,string term,CancellationToken ct)
    {
        var repo=await Git(project,["rev-parse","--is-inside-work-tree"],ct);
        if(repo.Code==0)
        {
            var list=await Git(project,["ls-files","-z","--cached","--others","--exclude-standard","--","."],ct);
            if(list.Code==0)return list.Output.Split('\0',StringSplitOptions.RemoveEmptyEntries)
                .Where(p=>p.Contains(term,StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(p=>Path.GetFileName(p).StartsWith(term,StringComparison.OrdinalIgnoreCase)).Take(24).ToArray();
        }
        return await Task.Run(()=>{
            var hits=new List<string>();var dirs=new Queue<string>();dirs.Enqueue(project);
            var options=new EnumerationOptions{IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.Hidden|FileAttributes.System};
            while(dirs.TryDequeue(out var dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    foreach(var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*",options))
                    {
                        ct.ThrowIfCancellationRequested();
                        if(entry is DirectoryInfo){if(!Ignored.Contains(entry.Name))dirs.Enqueue(entry.FullName);continue;}
                        var path=Path.GetRelativePath(project,entry.FullName).Replace('\\','/');
                        if(path.Contains(term,StringComparison.OrdinalIgnoreCase)){hits.Add(path);if(hits.Count==24)return hits.ToArray();}
                    }
                }catch(DirectoryNotFoundException){}
            }
            return hits.ToArray();
        },ct);
    }

    public static async Task<string[]> Changed(string project,CancellationToken ct)
    {
        var root=await Git(project,["rev-parse","--show-toplevel"],ct);
        if(root.Code!=0)throw new IOException("Git 저장소를 열 수 없습니다. "+root.Error);
        var status=await Git(project,["status","--porcelain=v1","-z","--no-renames","--untracked-files=all","--","."],ct);
        if(status.Code!=0)throw new IOException(status.Error);
        return status.Output.Split('\0',StringSplitOptions.RemoveEmptyEntries).Select(entry=>
            Path.GetRelativePath(project,Path.Combine(root.Output.Trim(),entry[3..])).Replace('\\','/')).ToArray();
    }
    public static async Task<string> Diff(string project,string path,CancellationToken ct)
    {
        string absolute=ProjectWorkspace.Resolve(project,path);
        var head=await Git(project,["rev-parse","--verify","--quiet","HEAD"],ct);
        if(head.Code!=0 && head.Code!=1)throw new IOException(head.Error);
        if(head.Code==0)
        {
            var tracked=await Git(project,["ls-tree","--name-only","-z","HEAD","--",path],ct);
            if(tracked.Code!=0)throw new IOException(tracked.Error);
            if(tracked.Output.Length>0)
            {
                var delta=await Git(project,["diff","--no-ext-diff","--no-textconv","HEAD","--",path],ct);
                if(delta.Code!=0)throw new IOException(delta.Error);
                return delta.Output;
            }
        }
        if(!File.Exists(absolute))return "";
        var added=await Git(project,["diff","--no-index","--no-ext-diff","--no-textconv","--","/dev/null",path],ct);
        if(added.Code is not (0 or 1))throw new IOException(added.Error);
        return added.Output;
    }
}
