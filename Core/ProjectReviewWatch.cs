namespace LocalWorkbench.Core;

// ReadDirectoryChangesW reports subtree changes without reading or enumerating project files.
internal sealed class ProjectReviewWatch : IDisposable
{
    private readonly FileSystemWatcher watcher;
    private readonly string? statePrefix;
    private readonly string projectPath;
    private readonly bool unity;
    private readonly string instance=Guid.NewGuid().ToString("N");
    private long revision;
    private Exception? failure;

    public ProjectReviewWatch(string project,string state)
    {
        static string Prefix(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        var statePath=Prefix(state);
        projectPath=Prefix(project);
        unity=WorkspaceSnapshot.IsUnityProject(project);
        if(statePath.Length>projectPath.Length && statePath.StartsWith(projectPath,StringComparison.OrdinalIgnoreCase))statePrefix=statePath;
        watcher=new FileSystemWatcher(project) {
            IncludeSubdirectories=true,
            NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size,
            InternalBufferSize=64*1024
        };
        watcher.Changed+=OnChange;
        watcher.Created+=OnChange;
        watcher.Deleted+=OnChange;
        watcher.Renamed+=(_,e)=>{if(Relevant(e.OldFullPath)||Relevant(e.FullPath))Interlocked.Increment(ref revision);};
        watcher.Error+=(_,e)=>{
            var error=e.GetException();
            if(error is not InternalBufferOverflowException)Volatile.Write(ref failure,error);
            Interlocked.Increment(ref revision);
        };
        try {watcher.EnableRaisingEvents=true;}
        catch {watcher.Dispose();throw;}
    }
    private bool Relevant(string path)
    {
        if(statePrefix!=null && (path.StartsWith(statePrefix,StringComparison.OrdinalIgnoreCase) ||
            path.Equals(Path.TrimEndingDirectorySeparator(statePrefix),StringComparison.OrdinalIgnoreCase)))return false;
        if(!unity || !path.StartsWith(projectPath,StringComparison.OrdinalIgnoreCase))return true;
        int end=path.IndexOf(Path.DirectorySeparatorChar,projectPath.Length);
        string top=path[projectPath.Length..(end<0?path.Length:end)];
        return !WorkspaceSnapshot.IsUnityCache(top);
    }
    private void OnChange(object sender,FileSystemEventArgs e) {if(Relevant(e.FullPath))Interlocked.Increment(ref revision);}
    public string Stamp(string contents)
    {
        if(Volatile.Read(ref failure) is {} error)throw new IOException("프로젝트 변경 감시가 중단되어 재검증이 필요합니다.",error);
        return instance+"/"+Interlocked.Read(ref revision)+"/"+contents;
    }
    public void Dispose()=>watcher.Dispose();
}
