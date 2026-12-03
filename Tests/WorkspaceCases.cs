using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LocalWorkbench.Core;

internal static class WorkspaceCases
{
    internal static async Task VerifyConcurrentEdits(string testRoot)
    {
        var root=Directory.CreateDirectory(Path.Combine(testRoot,"concurrent-edits")).FullName;
        var state=Path.Combine(testRoot,"concurrent-state");
        var first=new ProjectWorkspace(root,state);
        var second=new ProjectWorkspace(root,state);
        File.WriteAllText(Path.Combine(root,"shared.cs"),"base");
        async Task<WorkerRun> Proposal(ProjectWorkspace ws,string name)
        {
            var job=new WorkerRun{Title=name,Action="edit",Task=name,Paths=[name+".cs","shared.cs"]};
            await ws.Prepare(job,default);
            foreach(var path in job.Paths)File.WriteAllText(Path.Combine(job.WorkingDirectory!,path),name);
            await ws.Seal(job,default);
            return job;
        }
        var left=await Proposal(first,"left");
        var right=await Proposal(second,"right");
        async Task<bool> Apply(ProjectWorkspace ws,WorkerRun job)
        {
            try {await ws.Apply(job,new(),()=>{},default);return true;}
            catch(IOException ex) when(ex.Message.Contains("원본이 변경되었습니다")){return false;}
        }
        var applied=await Task.WhenAll(Apply(first,left),Apply(second,right));
        var winner=applied[0]?"left":"right";
        var loser=applied[0]?"right":"left";
        if(applied[0]==applied[1] || File.ReadAllText(Path.Combine(root,"shared.cs"))!=winner ||
            !File.Exists(Path.Combine(root,winner+".cs")) || File.Exists(Path.Combine(root,loser+".cs")))
            throw new Exception("Overlapping conversation edits overwrote a result or partially applied a conflict");
        Console.WriteLine("PASS concurrent conversations detect overlapping edits before writing any conflicting proposal files");
    }

    internal static async Task VerifyScopedEdit(string testRoot)
    {
        string root=Directory.CreateDirectory(Path.Combine(testRoot,"large-client")).FullName;
        Directory.CreateDirectory(Path.Combine(root,"Content"));
        string asset=Path.Combine(root,"Content","unrelated.pak");
        using var locked=new FileStream(asset,FileMode.Create,FileAccess.ReadWrite,FileShare.None);
        File.WriteAllText(Path.Combine(root,"target.cs"),"local edit");
        var ws=new ProjectWorkspace(root,Path.Combine(testRoot,"large-state"));
        await ws.Detect(default);
        var job=new WorkerRun {Title="target",Action="edit",Task="edit",Paths=["target.cs","new.cs"]};
        try
        {
            await ws.Prepare(job,default);
            if(File.ReadAllText(Path.Combine(job.WorkingDirectory!,"target.cs"))!="local edit" ||
                Directory.Exists(Path.Combine(job.WorkingDirectory!,"Content")))throw new Exception("Copied unrelated workspace input");
            File.WriteAllText(Path.Combine(job.WorkingDirectory!,"new.cs"),"added");
            await ws.Seal(job,default);
            await ws.Apply(job,new RunLedger(),()=>{},default);
            if(File.ReadAllText(Path.Combine(root,"new.cs"))!="added")throw new Exception("Missing scoped addition");
            var baseline=new WorkspaceSnapshot();
            await baseline.IncludeAsync(root,["target.cs"],default);
            File.WriteAllText(Path.Combine(root,"target.cs"),"updated");
            await baseline.IncludeAsync(root,["target.cs","later.cs"],default);
            File.WriteAllText(Path.Combine(root,"later.cs"),"added later");
            var changes=await baseline.CompareCurrent(root,default);
            if(changes.Files.Count!=2 || !changes.Files.Any(f=>f.Patch.Contains("local edit")))throw new Exception("Lost first-touch baseline");
        }
        finally {await ws.Release(job);}
        Console.WriteLine("PASS scoped edit applies with an unreadable unrelated asset");
    }
    public static async Task Verify(string testRoot)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        static void Check(bool ok, string what) { if (!ok) throw new Exception(what); Console.WriteLine("PASS " + what); }
        async Task<string> Run(string dir, string tool, string[] args, string? input = null)
        {
            var r = await ProjectWorkspace.Command(dir, tool, args, ct, input);
            if (r.Code != 0) throw new Exception(tool + " " + args[0] + ": " + r.Output + r.Error);
            return r.Output;
        }
        string git = Directory.CreateDirectory(Path.Combine(testRoot, "git-sample")).FullName;
        await Run(git, "git", ["init", "-q"]);
        var source = Path.Combine(git, "source.cs");
        await File.WriteAllTextAsync(source, "base", ct);
        await Run(git, "git", ["add", "source.cs"]);
        await Run(git, "git", ["-c", "user.name=Orche Test", "-c", "user.email=orche@example.invalid", "-c", "core.hooksPath=NUL", "commit", "-qm", "fixture"]);
        await File.WriteAllTextAsync(source, "staged", ct);
        await Run(git, "git", ["add", "source.cs"]);
        await File.WriteAllTextAsync(source, "unstaged", ct);
        await File.WriteAllTextAsync(Path.Combine(git, "local-only.cs"), "untracked", ct);
        await File.WriteAllTextAsync(Path.Combine(git, "unassigned.dat"), "unassigned", ct);
        var ws = new ProjectWorkspace(git, Path.Combine(testRoot, "git-state")); await ws.Detect(ct);
        var job = new WorkerRun { Title = "edit", Action = "edit", Task = "edit file", Paths = ["source.cs","local-only.cs"] };
        await ws.Prepare(job, ct);
        Check(!File.Exists(Path.Combine(job.WorkingDirectory!, "unassigned.dat")) && File.ReadAllText(Path.Combine(job.WorkingDirectory!, "source.cs")) == "unstaged" &&
            File.ReadAllText(Path.Combine(job.WorkingDirectory!, "local-only.cs")) == "untracked", "Git stages only assigned paths including untracked and locally modified files");
        File.AppendAllText(Path.Combine(job.WorkingDirectory!, "source.cs"), "+worker");
        await ws.Seal(job, ct); await ws.Release(job);
        var run = new RunLedger { Criteria = [new("build", "command", "dotnet build"), new("note", "review", "optional", false)] };
        await ws.Apply(job, run, () => { }, ct);
        await ws.Apply(job, run, () => { }, ct);
        Check(await Run(git, "git", ["show", ":source.cs"]) == "staged" && File.ReadAllText(source) == "unstaged+worker", "partial Git staging preserved and already applied proposal accepted");
        string sealedPath = Path.Combine(job.StagingDirectory!, "after", "source.cs");
        File.Delete(sealedPath);
        try { await ws.Apply(job, run, () => { }, ct); throw new Exception("accepted missing sealed file"); } catch (IOException) { }
        Check(File.ReadAllText(source) == "unstaged+worker", "missing proposal data cannot delete user files");
        File.AppendAllText(Path.Combine(git, ".git", "info", "exclude"), "\nlocal.cfg\n");
        string ignored = Path.Combine(git, "local.cfg");
        File.WriteAllText(ignored, "initial");
        var scoped = await ws.Fingerprint(ct, ["local.cfg"]);
        File.WriteAllText(ignored, "updated");
        Check(scoped != await ws.Fingerprint(ct, ["local.cfg"]), "explicitly assigned Git-ignored files participate in verification");
        string[] inputs=["source.cs","large.dat"];
        var rev = await ws.Fingerprint(ct,inputs);
        var checks = new[] { new ReviewCheck("build", "pass", "claimed") };
        run.Record(new("worker", "ok", []), checks, rev, git);
        Check(run.Missing(rev).Contains("build"), "a pass claim without the planned command is unverified");
        run.Record(new("worker", "ok", [new("dotnet build", 0)]), checks, rev, git);
        Check(run.Missing(rev).Contains("build"), "unknown command working directory cannot satisfy a root check");
        run.Record(new("worker", "ok", [new("dotnet build", 0, git)]), checks, rev, git);
        Check(!run.Missing(rev).Any(), "successful observed command satisfies required criterion, optional criterion can remain open");
        File.WriteAllBytes(Path.Combine(git, "large.dat"), new byte[600000]);
        var prior = await ws.Fingerprint(ct,inputs);
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(git, "large.dat"));
        using (var data = File.OpenWrite(Path.Combine(git, "large.dat"))) data.WriteByte(12);
        File.SetLastWriteTimeUtc(Path.Combine(git, "large.dat"), stamp);
        var current=await ws.Fingerprint(ct,inputs);
        Check(prior != current && run.Missing(current).Any(), "new file state invalidates evidence including large same-size same-time edits");

        string? server = Environment.GetEnvironmentVariable("ORCHE_TEST_P4D");
        if (string.IsNullOrEmpty(server))
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Perforce", "DVCS", "p4d.exe");
            if (File.Exists(installed)) server = installed;
        }
        if (string.IsNullOrEmpty(server)) { Console.WriteLine("SKIP disposable Perforce server (set ORCHE_TEST_P4D)"); return; }
        string db = Directory.CreateDirectory(Path.Combine(testRoot, "p4-server")).FullName;
        string client = Directory.CreateDirectory(Path.Combine(testRoot, "p4-client")).FullName;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var cfg = new ProcessStartInfo(server) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = db };
        string endpoint = "127.0.0.1:" + port;
        foreach (var a in new[] { "-r", db, "-p", endpoint, "-L", Path.Combine(db, "test.log"), "-J", "off", "-q" }) cfg.ArgumentList.Add(a);
        using var daemon = Process.Start(cfg)!;
        string[] keys = ["P4PORT", "P4CLIENT", "P4USER", "P4CONFIG", "P4CHARSET"];
        var saved = keys.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            string[] vals = [endpoint, "orche_fixture", "orche_fixture", "orche-test-config-unused", "none"];
            for (int i = 0; i < keys.Length; i++) Environment.SetEnvironmentVariable(keys[i], vals[i]);
            for (int i = 0; i < 40; i++) { if ((await ProjectWorkspace.Command(client, "p4", ["info"], ct)).Code == 0) break; await Task.Delay(100, ct); }
            await Run(client, "p4", ["client", "-i"], "Client: orche_fixture\nOwner: orche_fixture\nRoot: " + client + "\nView:\n\t//depot/... //orche_fixture/...\n");
            string path = Path.Combine(client, "existing.txt"), other = Path.Combine(client, "second.txt");
            File.WriteAllText(path, "base"); File.WriteAllText(other, "second");
            await Run(client, "p4", ["add", path, other]); await Run(client, "p4", ["submit", "-d", "isolated fixture"]);
            var clText = await Run(client, "p4", ["change", "-i"], "Change: new\nDescription:\n\tUser changes\n");
            var cl = System.Text.RegularExpressions.Regex.Match(clText, @"Change (\d+) created").Groups[1].Value;
            await Run(client, "p4", ["edit", "-c", cl, path]); File.AppendAllText(path, "+user");
            var perforce = new ProjectWorkspace(client, Path.Combine(testRoot, "p4-state")); await perforce.Detect(ct);
            using var lockedAsset=new FileStream(Path.Combine(client,"unrelated.pak"),FileMode.Create,FileAccess.Write,FileShare.None);
            var pjob = new WorkerRun { Title = "p4", Task = "p4", Action = "edit", Paths = ["existing.txt", "second.txt"] };
            await perforce.Prepare(pjob, ct);
            Check(!File.Exists(Path.Combine(pjob.WorkingDirectory!,"unrelated.pak")), "Perforce edit ignores unrelated locked assets");
            File.AppendAllText(Path.Combine(pjob.WorkingDirectory!, "existing.txt"), "+worker");
            File.AppendAllText(Path.Combine(pjob.WorkingDirectory!, "second.txt"), "+worker");
            await perforce.Seal(pjob, ct); await perforce.Release(pjob);
            await perforce.Apply(pjob, run, () => { }, ct);
            Check(File.ReadAllText(path) == "base+user+worker" && (await Run(client, "p4", ["opened", "-c", cl])).Contains("existing.txt")
                && run.Changelist != null && run.Changelist.ToString() != cl && (await Run(client, "p4", ["opened", "-c", run.Changelist.ToString()!])).Contains("second.txt"),
                "existing Perforce pending CL preserved; newly opened file goes into Orche CL");
            string nested=Directory.CreateDirectory(Path.Combine(client,"ProjectM")).FullName;
            string locked=Path.Combine(nested,"tracked.cs");
            File.WriteAllText(locked,"before");
            await Run(client,"p4",["add",locked]);
            await Run(client,"p4",["submit","-d","scoped config fixture",locked]);
            Check(File.GetAttributes(locked).HasFlag(FileAttributes.ReadOnly),"Perforce fixture begins read-only");
            File.WriteAllText(Path.Combine(client,"p4config.txt"),"P4PORT="+endpoint+"\nP4CLIENT=orche_fixture\nP4USER=orche_fixture\n");
            Environment.SetEnvironmentVariable("P4CONFIG",null);
            Environment.SetEnvironmentVariable("P4PORT","127.0.0.1:1");
            var nestedWorkspace=new ProjectWorkspace(nested,Path.Combine(testRoot,"nested-state"));
            await nestedWorkspace.Detect(ct);
            var edit=new WorkerRun {Title="nested",Task="write",Action="edit",Paths=["tracked.cs"]};
            await nestedWorkspace.Prepare(edit,ct);
            File.WriteAllText(Path.Combine(edit.WorkingDirectory!,"tracked.cs"),"after");
            await nestedWorkspace.Seal(edit,ct);
            await nestedWorkspace.Release(edit);
            var nestedRun=new RunLedger();
            await nestedWorkspace.Apply(edit,nestedRun,()=>{},ct);
            var opened=await Run(nested,"p4",["-E","P4CONFIG=p4config.txt","opened",locked]);
            Check(nestedRun.Changelist!=null && File.ReadAllText(locked)=="after" && opened.Contains("change "+nestedRun.Changelist),
                "parent p4config.txt opens read-only source in the right CL without changing global settings");
        }
        finally
        {
            for (int i = 0; i < keys.Length; i++) Environment.SetEnvironmentVariable(keys[i], saved[i]);
            if (!daemon.HasExited) { daemon.Kill(true); await daemon.WaitForExitAsync(); }
        }
    }
}
