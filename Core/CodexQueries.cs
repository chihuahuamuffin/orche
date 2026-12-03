using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

// A short-lived stdio connection for read-only app-server queries, without a thread or turn.
internal sealed class CodexQueries : IAsyncDisposable
{
    private readonly Process process;
    private readonly Task<string> stderr;
    private readonly CancellationToken token;
    private readonly CancellationTokenRegistration stop;
    private int nextId;

    public CodexQueries(string cwd,CancellationToken token)
    {
        this.token=token;
        process=LocalCli.Start(LocalCli.Find(false),["app-server","--listen","stdio://"],cwd);
        stderr=LocalCli.ErrorTail(process);
        stop=token.Register(()=>LocalCli.Stop(process));
    }
    private async Task Send(object message)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(),token);
        await process.StandardInput.FlushAsync(token);
    }
    public async Task Initialize()
    {
        await Request("initialize",new {clientInfo=new {name="local-workbench",version="1.0"}});
        await Send(new {method="initialized"});
    }
    public async Task<JsonNode> Request(string method,object args)
    {
        int id=++nextId;
        await Send(new {id,method,@params=args});
        while(await process.StandardOutput.ReadLineAsync(token) is string line)
        {
            if(string.IsNullOrWhiteSpace(line))continue;
            var msg=JsonNode.Parse(line);
            if(msg?["id"]?.ToString()!=id.ToString(System.Globalization.CultureInfo.InvariantCulture))continue;
            return msg["result"]??throw new IOException(msg["error"]?["message"]?.ToString()??"Codex 조회 실패");
        }
        throw new IOException("Codex 연결이 종료됐습니다. "+await stderr.WaitAsync(token));
    }
    public async ValueTask DisposeAsync()
    {
        stop.Dispose();
        try { LocalCli.Stop(process);await stderr; }
        finally { process.Dispose(); }
    }
}
