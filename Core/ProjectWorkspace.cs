using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace LocalWorkbench.Core;

internal sealed record ToolResult(int Code, string Output, string Error);
internal sealed class ProjectWorkspace(string project, string state)
{
    private static readonly StringComparison Paths = StringComparison.OrdinalIgnoreCase;
    private readonly string root = Path.GetFullPath(project);
    private readonly string stateRoot = Path.GetFullPath(state);
    private string? gitRoot;
    private bool p4;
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
        if (git.Code == 0) { gitRoot = Path.GetFullPath(git.Output.Trim()); return; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var where = await Command(root, "p4", ["-ztag", "where", Path.Combine(root, "__orche_mapping_probe__")], timeout.Token);
            p4 = where.Code == 0 && where.Output.Contains("... depotFile ") && !where.Output.Contains("... unmap");
            if (!p4 && HasP4Config()) throw new IOException("Perforce 매핑을 확인할 수 없습니다. " + where.Error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !HasP4Config()) { }
    }

    private bool HasP4Config()
    {
        var name = Environment.GetEnvironmentVariable("P4CONFIG") ?? ".p4config";
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, Path.GetFileName(name)))) return true;
        return false;
    }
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
    private async Task<string[]> Inputs(CancellationToken ct)
    {
        IEnumerable<string> names;
        if (gitRoot != null)
        {
            var list = await Command(root, "git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "."], ct);
            if (list.Code != 0) throw new IOException(list.Error);
            names = list.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            var paths = new List<string>();
            var dirs = new Stack<string>(); dirs.Push(root);
            bool unity = Directory.Exists(Path.Combine(root, "ProjectSettings"));
            while (dirs.TryPop(out var dir))
                foreach (var path in Directory.EnumerateFileSystemEntries(dir))
                {
                    ct.ThrowIfCancellationRequested();
                    if (path.Equals(stateRoot, Paths)) continue;
                    var attr = File.GetAttributes(path);
                    if (attr.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("연결 경로의 검사 범위를 확인할 수 없습니다: " + path);
                    if (attr.HasFlag(FileAttributes.Directory))
                    {
                        string n = Path.GetFileName(path);
                        if (n is ".git" or ".vs" or "bin" or "obj" or "node_modules" || unity && dir == root && n is ("Library" or "Temp" or "Logs")) continue;
                        dirs.Push(path);
                    }
                    else paths.Add(Path.GetRelativePath(root, path));
                }
            names = paths;
        }
        return names.Select(n => n.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !Under(Path.GetFullPath(Path.Combine(root, n)), stateRoot))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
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
    public async Task<string> Fingerprint(CancellationToken ct, IEnumerable<string>? explicitPaths = null)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var inputs = (await Inputs(ct)).Concat(explicitPaths ?? []).Select(n => n.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        foreach (var n in inputs)
        {
            var path = Resolve(root, n);
            var hash = await Hash(path, ct);
            if (hash != "-") digest.AppendData(Encoding.UTF8.GetBytes(n + "\0" + hash + "\0"));
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
    public ProjectWorkspace ValidationCopy(WorkerRun job) => new(job.WorkingDirectory!, Path.Combine(job.StagingDirectory!, "validation-state"))
    {
        gitRoot = job.GitWorktree ? job.WorkingDirectory : null
    };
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
        if (string.Equals(gitRoot, root, Paths))
        {
            var head = await Command(root, "git", ["rev-parse", "--verify", "HEAD"], ct);
            if (head.Code == 0)
            {
                var add = await Command(root, "git", ["-c", "core.hooksPath=NUL", "worktree", "add", "--detach", "--no-checkout", work, head.Output.Trim()], ct);
                if (add.Code != 0) throw new IOException(add.Error);
                job.GitWorktree = true;
                var index = await Command(work, "git", ["read-tree", "HEAD"], ct);
                if (index.Code != 0) throw new IOException(index.Error);
            }
        }
        Directory.CreateDirectory(work);
        foreach (var n in (await Inputs(ct)).Concat(job.Paths ?? []).Concat(explicitPaths ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string src = Resolve(root, n);
            if (File.Exists(src)) await Copy(src, Resolve(work, n), ct);
        }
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
        var opened = await Command(root, "p4", ["-ztag", "opened", spec], ct);
        if (opened.Output.Contains("... action "))
        {
            if (!deletion && (opened.Output.Contains("... action delete") || opened.Output.Contains("... action move/delete")))
                throw new IOException("삭제 상태인 기존 CL의 파일을 덮어쓸 수 없습니다: " + path);
            if (deletion && !opened.Output.Contains("... action delete")) throw new IOException("기존 CL의 열린 파일을 삭제하려면 별도 해결이 필요합니다: " + path);
            return;
        }
        if (ledger.Changelist == null)
        {
            var cl = await Command(root, "p4", ["change", "-i"], ct, "Change: new\n\nDescription:\n\tOrche " + ledger.Id + "\n");
            var m = System.Text.RegularExpressions.Regex.Match(cl.Output, @"Change (\d+) created");
            if (cl.Code != 0 || !m.Success) throw new IOException("작업 CL 생성 실패: " + cl.Error + cl.Output);
            ledger.Changelist = int.Parse(m.Groups[1].Value); save();
        }
        var stat = await Command(root, "p4", ["-ztag", "fstat", spec], ct);
        bool tracked = stat.Output.Contains("... haveRev ");
        if (!tracked && (!exists || deletion)) return;
        string op = deletion ? "delete" : tracked ? "edit" : "add";
        var res = await Command(root, "p4", [op, "-c", ledger.Changelist.Value.ToString(), spec], ct);
        if (res.Code != 0) throw new IOException(res.Error + res.Output);
        var confirm = await Command(root, "p4", ["-ztag", "opened", spec], ct);
        if (confirm.Code != 0 || !confirm.Output.Contains("... action " + op) || !confirm.Output.Split('\n').Any(l => l.TrimEnd() == "... change " + ledger.Changelist))
            throw new IOException("Perforce 작업 CL에 열린 파일을 확인할 수 없습니다: " + path);
    }
    public async Task Apply(WorkerRun job, RunLedger ledger, Action save, CancellationToken ct)
    {
        if (job.StagingDirectory == null || job.Paths == null) throw new IOException("수정안 파일이 없습니다.");
        if (!Directory.Exists(Path.Combine(job.StagingDirectory, "before")) || !Directory.Exists(Path.Combine(job.StagingDirectory, "after")))
            throw new IOException("수정안 보관 폴더를 확인할 수 없습니다.");
        foreach (var n in job.Paths)
        {
            var local = await Hash(Resolve(root, n), ct);
            var before = await Hash(Resolve(Path.Combine(job.StagingDirectory, "before"), n), ct);
            var after = await Hash(Resolve(Path.Combine(job.StagingDirectory, "after"), n), ct);
            if (job.Manifest != null && !job.Manifest.Contains(new ProposalFile(n, before, after)) || job.Manifest == null && after == "-")
                throw new IOException("보관된 수정안의 내용을 확인할 수 없습니다: " + n);
            if (local != before && local != after) throw new IOException("작업 중 원본이 변경되었습니다: " + n);
        }
        foreach (var n in job.Paths)
        {
            string dest = Resolve(root, n), before = Resolve(Path.Combine(job.StagingDirectory, "before"), n), after = Resolve(Path.Combine(job.StagingDirectory, "after"), n);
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
            if (await Hash(dest, ct) != expected) throw new IOException("반영 결과 불일치: " + n);
        }
    }
}
