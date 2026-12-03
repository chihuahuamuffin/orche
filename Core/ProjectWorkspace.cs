using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace LocalWorkbench.Core;

internal sealed record ToolResult(int Code, string Output, string Error);
internal sealed class ProjectWorkspace(string project, string state)
{
    private static readonly StringComparison Paths = StringComparison.OrdinalIgnoreCase;
    private static readonly Dictionary<string, Task> filesBeingApplied = new(StringComparer.OrdinalIgnoreCase);
    private readonly string root = Path.GetFullPath(project);
    private readonly string stateRoot = Path.GetFullPath(state);
    private bool p4;
    private string? localConfig;
    private static string? Tool(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Select(p => p.Trim('"')).Where(Path.IsPathFullyQualified).Select(p => Path.Combine(p, name + ".exe")).FirstOrDefault(File.Exists);

    internal static async Task<ToolResult> Command(string cwd, string exe, string[] args, CancellationToken ct, string? stdin = null)
    {
        var binary = Tool(exe);
        if (binary == null) return new(127, "", exe + " 실행 파일 없음");
        using var proc = LocalCli.Start(binary, args, cwd);
        using var stop = ct.Register(() => LocalCli.Stop(proc));
        var output = proc.StandardOutput.ReadToEndAsync(ct);
        var error = proc.StandardError.ReadToEndAsync(ct);
        if (stdin != null) await proc.StandardInput.WriteAsync(stdin.AsMemory(), ct);
        proc.StandardInput.Close();
        await proc.WaitForExitAsync(ct);
        return new(proc.ExitCode, await output, await error);
    }

    public async Task Detect(CancellationToken ct)
    {
        var git = await Command(root, "git", ["rev-parse", "--show-toplevel"], ct);
        if (git.Code == 0) return;
        // p4 set includes per-user/registry settings that need not be present in the process environment.
        var setting=await Command(root,"p4",["set","-q","P4CONFIG"],ct);
        const string prefix="P4CONFIG=";
        string? configured=setting.Output.Split('\n').FirstOrDefault(s=>s.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))?[prefix.Length..].Trim();
        string? config=FindProjectConfig(configured);
        if(config!=null && string.IsNullOrEmpty(configured))localConfig=Path.GetFileName(config);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var where = await P4(["-ztag", "where", Path.Combine(root, "__orche_mapping_probe__")], timeout.Token);
            p4 = where.Code == 0 && where.Output.Contains("... depotFile ") && !where.Output.Contains("... unmap");
            if (!p4 && config!=null) throw new IOException($"Perforce 작업공간 매핑을 확인할 수 없습니다. {config}의 연결과 로그인 상태를 확인한 뒤 다시 시도하세요. " + where.Error.Trim());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if(config!=null)throw new IOException($"Perforce 연결 시간이 초과되었습니다. {config}의 연결을 확인한 뒤 다시 시도하세요.");
        }
    }

    private string? FindProjectConfig(string? configured)
    {
        string[] candidates=string.IsNullOrEmpty(configured)?[".p4config","p4config.txt"]:[configured];
        string profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
        {
            // A home or drive-level file does not establish that every child project uses Perforce.
            if(string.IsNullOrEmpty(configured) && (d.Parent==null || d.FullName.Equals(profile,Paths)))break;
            foreach(var name in candidates)
            {
                string path=Path.Combine(d.FullName,name);
                if(File.Exists(path))return path;
            }
        }
        return null;
    }
    private Task<ToolResult> P4(string[] args,CancellationToken ct,string? stdin=null) =>
        Command(root,"p4",localConfig==null?args:["-E","P4CONFIG="+localConfig,..args],ct,stdin);
    private static bool Under(string path, string dir) => path.StartsWith(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar, Paths);
    internal static string Resolve(string dir, string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".." || p.Equals(".git", Paths) || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.EndsWith('.') || p.EndsWith(' ')))
            throw new IOException("허용되지 않은 작업 경로: " + relative);
        string path = Path.GetFullPath(dir);
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            try { if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("연결 경로는 별도 확인이 필요합니다: " + relative); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }
    internal static async Task<string> Hash(string file, CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        }
        catch (FileNotFoundException) { return "-"; }
        catch (DirectoryNotFoundException) { return "-"; }
    }
    public async Task<string> Fingerprint(CancellationToken ct, IEnumerable<string> inputs)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("orche-file-scope-v1\0"u8);
        foreach (var n in inputs.Select(n=>n.Replace('\\','/')).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var path = Resolve(root, n);
            var hash = await Hash(path, ct);
            digest.AppendData(Encoding.UTF8.GetBytes(n.ToUpperInvariant() + "\0" + hash + "\0"));
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
    public ProjectWorkspace ValidationCopy(WorkerRun job) => new(job.WorkingDirectory!, Path.Combine(job.StagingDirectory!, "validation-state"));
    private static async Task Copy(string src, string dst, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        using var input = File.OpenRead(src);
        using var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true);
        await input.CopyToAsync(output, ct);
    }
    public async Task Prepare(WorkerRun job, CancellationToken ct, IEnumerable<string>? explicitPaths = null)
    {
        string area = Path.Combine(stateRoot, "parallel-edits", job.Id);
        string work = Path.Combine(area, "work");
        job.StagingDirectory = area; job.WorkingDirectory = work;
        Directory.CreateDirectory(area);
        Directory.CreateDirectory(work);
        foreach (var n in (job.Paths ?? []).Concat(explicitPaths ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            string src = Resolve(root, n);
            if(Directory.Exists(src) || Under(src,stateRoot))throw new IOException("개별 프로젝트 파일 경로가 필요합니다: "+n);
            if (File.Exists(src)) await Copy(src, Resolve(work, n), ct);
        }
        if(job.Action!="edit")return;
        Directory.CreateDirectory(Path.Combine(area, "before")); Directory.CreateDirectory(Path.Combine(area, "after"));
        foreach (var n in job.Paths ?? [])
        {
            string initial = Resolve(work, n);
            if (File.Exists(initial)) await Copy(initial, Resolve(Path.Combine(area, "before"), n), ct);
            else Directory.CreateDirectory(Path.GetDirectoryName(initial)!);
        }
    }
    public async Task Seal(WorkerRun job, CancellationToken ct)
    {
        var manifest = new List<ProposalFile>();
        foreach (var n in job.Paths!)
        {
            string src = Resolve(job.WorkingDirectory!, n);
            string after = Resolve(Path.Combine(job.StagingDirectory!, "after"), n);
            if (File.Exists(src)) await Copy(src, after, ct);
            manifest.Add(new(n, await Hash(Resolve(Path.Combine(job.StagingDirectory!, "before"), n), ct), await Hash(after, ct)));
        }
        job.Manifest = manifest.ToArray();
    }
    public async Task Release(WorkerRun job)
    {
        if (job.WorkingDirectory == null || job.StagingDirectory == null) return;
        string area = Path.Combine(stateRoot, "parallel-edits", job.Id);
        string path = Path.GetFullPath(job.WorkingDirectory);
        if (!Under(area, stateRoot) || !path.Equals(Path.Combine(area, "work"), Paths)) return;
        if (job.GitWorktree)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await Command(root, "git", ["worktree", "remove", "--force", path], timeout.Token);
            if (result.Code != 0) throw new IOException(result.Error);
        }
        else if (Directory.Exists(path)) Directory.Delete(path, true);
        job.WorkingDirectory = null;
    }

    private async Task PrepareP4(string path, bool exists, bool deletion, RunLedger ledger, Action save, CancellationToken ct)
    {
        var spec = path.Replace("%", "%25").Replace("#", "%23").Replace("@", "%40").Replace("*", "%2A");
        var opened = await P4(["-ztag", "opened", spec], ct);
        if (opened.Output.Contains("... action "))
        {
            if (!deletion && (opened.Output.Contains("... action delete") || opened.Output.Contains("... action move/delete")))
                throw new IOException("삭제 상태인 기존 CL의 파일을 덮어쓸 수 없습니다: " + path);
            if (deletion && !opened.Output.Contains("... action delete")) throw new IOException("기존 CL의 열린 파일을 삭제하려면 별도 해결이 필요합니다: " + path);
            return;
        }
        if (ledger.Changelist == null)
        {
            var cl = await P4(["change", "-i"], ct, "Change: new\n\nDescription:\n\tOrche " + ledger.Id + "\n");
            var m = System.Text.RegularExpressions.Regex.Match(cl.Output, @"Change (\d+) created");
            if (cl.Code != 0 || !m.Success) throw new IOException("작업 CL 생성 실패: " + cl.Error + cl.Output);
            ledger.Changelist = int.Parse(m.Groups[1].Value); save();
        }
        var stat = await P4(["-ztag", "fstat", spec], ct);
        bool tracked = stat.Output.Contains("... haveRev ");
        if (!tracked && (!exists || deletion)) return;
        string op = deletion ? "delete" : tracked ? "edit" : "add";
        var res = await P4([op, "-c", ledger.Changelist.Value.ToString(), spec], ct);
        if (res.Code != 0) throw new IOException($"p4 {op} 실패 · {path}. Perforce 로그인, 파일 잠금 및 쓰기 권한을 확인하세요. "+res.Error+res.Output);
        var confirm = await P4(["-ztag", "opened", spec], ct);
        if (confirm.Code != 0 || !confirm.Output.Contains("... action " + op) || !confirm.Output.Split('\n').Any(l => l.TrimEnd() == "... change " + ledger.Changelist))
            throw new IOException("Perforce 작업 CL에 열린 파일을 확인할 수 없습니다: " + path);
    }
    public async Task Apply(WorkerRun job, RunLedger ledger, Action save, CancellationToken ct)
    {
        if (job.StagingDirectory == null || job.Paths == null) throw new IOException("수정안 파일이 없습니다.");
        var paths = job.Paths.Select(n => Resolve(root, n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Reserve every destination together so overlapping chats recheck the baseline after the first write.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task? previous;
            lock (filesBeingApplied)
            {
                previous = paths.Select(p => filesBeingApplied.GetValueOrDefault(p)).FirstOrDefault(task => task != null);
                if (previous == null)
                {
                    foreach (var path in paths) filesBeingApplied.Add(path, finished.Task);
                    break;
                }
            }
            await previous.WaitAsync(ct);
        }
        try { await ApplyFiles(job, ledger, save, ct); }
        finally
        {
            lock (filesBeingApplied)
                foreach (var path in paths) filesBeingApplied.Remove(path);
            finished.SetResult();
        }
    }

    private async Task ApplyFiles(WorkerRun job, RunLedger ledger, Action save, CancellationToken ct)
    {
        var staging = job.StagingDirectory!;
        var paths = job.Paths!;
        if (!Directory.Exists(Path.Combine(staging, "before")) || !Directory.Exists(Path.Combine(staging, "after")))
            throw new IOException("수정안 보관 폴더를 확인할 수 없습니다.");
        foreach (var n in paths)
        {
            var local = await Hash(Resolve(root, n), ct);
            var before = await Hash(Resolve(Path.Combine(staging, "before"), n), ct);
            var after = await Hash(Resolve(Path.Combine(staging, "after"), n), ct);
            if (job.Manifest != null && !job.Manifest.Contains(new ProposalFile(n, before, after)) || job.Manifest == null && after == "-")
                throw new IOException("보관된 수정안의 내용을 확인할 수 없습니다: " + n);
            if (local != before && local != after) throw new IOException("작업 중 원본이 변경되었습니다: " + n);
        }
        foreach (var n in paths)
        {
            string dest = Resolve(root, n), before = Resolve(Path.Combine(staging, "before"), n), after = Resolve(Path.Combine(staging, "after"), n);
            var expected = await Hash(after, ct); var original = await Hash(before, ct); var current = await Hash(dest, ct);
            if (job.Manifest != null && !job.Manifest.Contains(new ProposalFile(n, original, expected)))
                throw new IOException("수정안의 내용이 변경되었습니다: " + n);
            if (expected == current)
            {
                if (p4 && original == "-" && expected != "-") await PrepareP4(dest, true, false, ledger, save, ct);
                continue;
            }
            if (original != current) throw new IOException("작업 중 원본이 변경되었습니다: " + n);
            if (p4) await PrepareP4(dest, current != "-", expected == "-", ledger, save, ct);
            try
            {
                if (expected == "-") { if (File.Exists(dest)) File.Delete(dest); }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    string tmp = Path.Combine(Path.GetDirectoryName(dest)!, ".orche-" + Guid.NewGuid().ToString("N") + ".tmp");
                    try
                    {
                        await Copy(after, tmp, ct);
                        if (await Hash(dest, ct) != current) throw new IOException("통합 중 원본이 변경되었습니다: " + n);
                        File.Move(tmp, dest, true);
                    }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }
                    if (p4 && current == "-") await PrepareP4(dest, true, false, ledger, save, ct);
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                string hint=p4?"Perforce에서 파일이 편집용으로 열려 있는지와 Windows 쓰기 권한을":"파일의 읽기 전용 속성과 폴더 쓰기 권한을";
                throw new UnauthorizedAccessException($"원본 파일 쓰기가 거부되었습니다 · {dest}. {hint} 확인한 뒤 기존 수정안 반영을 다시 요청하세요.",ex);
            }
            if (await Hash(dest, ct) != expected) throw new IOException("반영 결과 불일치: " + n);
        }
    }
}
