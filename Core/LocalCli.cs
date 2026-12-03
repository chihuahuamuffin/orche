using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LocalWorkbench.Core;

internal static class LocalCli
{
    internal static Process Start(string exe, IEnumerable<string> args, string cwd)
    {
        var info = new ProcessStartInfo(exe) {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException($"실행 파일을 시작할 수 없습니다: {exe}");
    }
    internal static string Find(bool neon)
    {
        string? configured = Environment.GetEnvironmentVariable(neon ? "NEON_WORKBENCH_AGY" : "NEON_WORKBENCH_CODEX");
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured) : throw new FileNotFoundException("설정한 CLI 경로가 없습니다.", configured);
        foreach (string raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string dir = raw.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var direct = Path.Combine(dir, neon ? "agy.exe" : "codex.exe");
            if (File.Exists(direct)) return direct;
            if (!neon)
            {
                var native = Path.Combine(dir,"node_modules","@openai","codex","node_modules","@openai","codex-win32-x64","vendor","x86_64-pc-windows-msvc","bin","codex.exe");
                if (File.Exists(native)) return native;
            }
        }
        if (neon)
        {
            var dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".t3","tools","antigravity-acp","win32-x64");
            var active=Path.Combine(dir,"active.json");
            if (File.Exists(active))
            {
                using var json=JsonDocument.Parse(File.ReadAllText(active));
                var id=json.RootElement.GetProperty("releaseId").GetString();
                if (id is {Length:64} && id.All(Uri.IsHexDigit))
                {
                    var bin=Path.Combine(dir,"versions",id,"agy.exe");
                    if (File.Exists(bin)) return bin;
                }
            }
        }
        throw new FileNotFoundException(neon ? "agy.exe를 찾을 수 없습니다. NEON_WORKBENCH_AGY에 전체 경로를 지정하세요." : "codex.exe를 찾을 수 없습니다. NEON_WORKBENCH_CODEX에 전체 경로를 지정하세요.");
    }
    internal static void Stop(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree:true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) when (p.HasExited) { }
    }
    internal static async Task<string> ErrorTail(Process p)
    {
        var tail=new StringBuilder();
        char[] buffer=new char[2048];
        int size;
        while ((size=await p.StandardError.ReadAsync(buffer))>0)
        {
            tail.Append(buffer,0,size);
            if (tail.Length>4096) tail.Remove(0,tail.Length-4096);
        }
        return tail.ToString().Trim();
    }
}
