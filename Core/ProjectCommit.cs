namespace LocalWorkbench.Core;


internal static class ProjectCommit
{
    private static readonly SemaphoreSlim Gate=new(1);
    internal static async Task<string?> Create(string project,string message,string[] files,
        Func<bool> stillCurrent,CancellationToken ct)
    {
        var paths=files.Select(f=>f.Replace('\\','/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        async Task<string> Git(string[] args,CancellationToken token)
        {
            var result=await ProjectWorkspace.Command(project,"git",["--literal-pathspecs",..args],token);
            if(result.Code!=0)throw new IOException("git "+args[0]+" 실패: "+(result.Error+result.Output).Trim());
            return result.Output;
        }
        async Task<string[]> Hashes()
        {
            var hashes=new List<string>();
            foreach(string f in paths)
            {
                string path=ProjectWorkspace.Resolve(project,f);
                if(Directory.Exists(path))throw new IOException("파일 단위로 커밋 대상을 지정하세요: "+f);
                hashes.Add(await ProjectWorkspace.Hash(path,ct));
            }
            return hashes.ToArray();
        }
        var branch=(await Git(["symbolic-ref","--short","HEAD"],ct)).Trim();
        async Task<string> Status()=>await Git(["status","--porcelain=v1","--no-renames","--untracked-files=all","--",..paths],ct);
        var hashes=await Hashes();
        var initial=await Status();
        if(initial.Length==0)throw new IOException("지정한 파일에 커밋할 변경이 없습니다.");
        async Task<string> Head()
        {
            var r=await ProjectWorkspace.Command(project,"git",["rev-parse","--verify","--quiet","HEAD"],ct);
            if(r.Code is not (0 or 1))throw new IOException(r.Error);
            return r.Output.Trim();
        }
        var head=await Head();

        await Gate.WaitAsync(ct);
        try
        {
            if(!stillCurrent())return null;
            if((await Git(["symbolic-ref","--short","HEAD"],ct)).Trim()!=branch ||
               await Head()!=head || await Status()!=initial ||
               !(await Hashes()).SequenceEqual(hashes))
                throw new IOException("확인하는 동안 대상 파일이나 브랜치가 변경됐습니다. 현재 변경을 다시 확인하세요.");
            var added=(await Git(["ls-files","--others","--exclude-standard","-z","--",..paths],ct)).Split('\0',StringSplitOptions.RemoveEmptyEntries);
            ct.ThrowIfCancellationRequested();
            if(!stillCurrent())return null;
            // Git needs an index entry for untracked paths in a path-limited commit.
            if(added.Length>0)await Git(["add","--intent-to-add","--",..added],CancellationToken.None);
            try {return (await Git(["commit","--only","-m",message,"--",..paths],CancellationToken.None)).Trim();}
            catch(IOException ex) when(added.Length>0)
            {
                throw new IOException(ex.Message+"\n신규 파일은 git add -N 상태일 수 있습니다. 기존 스테이징은 유지됩니다.",ex);
            }
        }
        finally{Gate.Release();}
    }
}
