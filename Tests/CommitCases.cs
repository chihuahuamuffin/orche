using LocalWorkbench.Core;

internal static class CommitCases
{
    public static async Task Verify(string root)
    {
        var repo=Directory.CreateDirectory(Path.Combine(root,"commit-fixture")).FullName;
        async Task<string> Git(params string[] args)
        {
            var r=await ProjectWorkspace.Command(repo,"git",args,default);
            if(r.Code!=0)throw new Exception(r.Error);
            return r.Output.Trim();
        }
        await Git("init","-b","main");await Git("config","user.name","Fixture");await Git("config","user.email","fixture@example.invalid");
        await Git("config","core.hooksPath",Path.Combine(repo,"fixture-hooks"));
        await Git("config","commit.gpgsign","false");
        File.WriteAllText(Path.Combine(repo,"tracked"),"base");
        await ProjectCommit.Create(repo,"initial",["tracked"],()=>true,default);
        File.WriteAllText(Path.Combine(repo,"tracked"),"modified");
        File.WriteAllText(Path.Combine(repo,"new file"),"new");
        File.WriteAllText(Path.Combine(repo,"unrelated"),"keep staged");
        await Git("add","unrelated");
        string[] files=["tracked","new file"];
        var paths=await ProjectFiles.Changed(repo,default);
        if(!paths.Contains("tracked") || !paths.Contains("new file") ||
           !(await ProjectFiles.Find(repo,"ew fil",default)).Contains("new file") ||
           !(await ProjectFiles.Diff(repo,"tracked",default)).Contains("+modified") ||
           !(await ProjectFiles.Diff(repo,"new file",default)).Contains("+new"))
            throw new Exception("working diff or project file lookup failed");
        var declined=await ProjectCommit.Create(repo,"cancel",files,()=>false,default);
        if(declined!=null || await Git("diff","--cached","--name-only")!="unrelated")throw new Exception("cancel altered index");
        await ProjectCommit.Create(repo,"scoped commit",files,()=>true,default);
        if(await Git("log","-1","--format=%s")!="scoped commit" || await Git("diff","--cached","--name-only")!="unrelated" ||
           await Git("show","HEAD:new file")!="new")throw new Exception("scoped commit failed");
        File.Delete(Path.Combine(repo,"tracked"));
        await ProjectCommit.Create(repo,"remove",["tracked"],()=>true,default);
        if((await Git("ls-tree","--name-only","HEAD")).Contains("tracked"))throw new Exception("deletion not committed");
        File.WriteAllText(Path.Combine(repo,"new file"),"next");
        try {await ProjectCommit.Create(repo,"stale",["new file"],()=>{File.WriteAllText(Path.Combine(repo,"new file"),"external");return true;},default);throw new Exception("stale approval accepted");}
        catch(IOException e) when(e.Message.Contains("다시 확인")){}
        Console.WriteLine("PASS local Git commits for new, modified and deleted files, cancellation, concurrent change and preservation of staged files");
    }
}
