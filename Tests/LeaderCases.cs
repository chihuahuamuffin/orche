using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class LeaderCases
{
    private sealed class FakeApi : HttpMessageHandler
    {
        public bool ReceivedNote;
        public int Calls;
        public bool ChargeDenied;
        public bool StreamDenied;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            if(request.Headers.Authorization?.Parameter!="test-key" || request.RequestUri?.AbsolutePath!="/v1/responses")
                throw new Exception("API credentials or endpoint mismatch");
            var body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            if((string?)body["model"]!="chat-latest" || body["input"]![0]!["content"]![0]!["text"]!.GetValue<string>().Contains("remember-blue")==false)
                throw new Exception("Missing model or cross-provider handoff");
            ReceivedNote=body["input"]![0]!["content"]![0]!["text"]!.GetValue<string>().Contains("shared-insight");
            if(ChargeDenied)return new(HttpStatusCode.TooManyRequests){Content=new StringContent("""{"error":{"code":"credit_balance_exhausted"}}""")};
            var events=StreamDenied?new[]{"""{"type":"response.failed","response":{"error":{"code":"credit_balance_exhausted"}}}"""}:
                new[]{JsonSerializer.Serialize(new {type="response.output_text.delta",delta=JsonSerializer.Serialize(new {action="reply",report="작업을 기억합니다.",noteOps=new[]{new {op="upsert",scope="project",id="shared-insight",text="Prior observation"}}})}),"""{"type":"response.completed"}"""};
            return new(HttpStatusCode.OK){Content=new StringContent(string.Join("\n\n",events.Select(e=>"data: "+e)),Encoding.UTF8,"text/event-stream")};
        }
    }
    public static async Task Verify(string root)
    {
        var previous=Environment.GetEnvironmentVariable("NEON_WORKBENCH_CODEX");
        Environment.SetEnvironmentVariable("NEON_WORKBENCH_CODEX",Environment.ProcessPath);
        try
        {
            using var store=new ConversationStore(Path.Combine(root,"leaders"));
            var api=new FakeApi();using var http=new HttpClient(api);
            var runner=new WorkbenchRunner(()=>"test-key",http);
            var chat=new Conversation{Project=root,NeonSession="old-acp-session",Coordinator=new("api:chat-latest","API · ChatGPT Instant")};
            chat.Messages.Add(new("나","요청","remember-blue"));
            await runner.Run(chat,"이어서 답해",[],false,store.DirectoryPath,store.Save,default);
            if(chat.Status!="완료" || chat.Messages.Last().Text!="작업을 기억합니다.")throw new Exception("API leader: "+chat.Messages.Last().Text);
            api.ChargeDenied=true;
            await runner.Run(chat,"계속",[],false,store.DirectoryPath,store.Save,default);
            if(!api.ReceivedNote || !TranscriptPresentation.IsRuntimeOutcome(chat.Messages.Last()) || store.Load().Single().Status!="중지됨" || chat.Messages.Last().Kind!="크레딧 소진" || api.Calls!=2)throw new Exception("Quota stop was not durable");
            api.ChargeDenied=false;api.StreamDenied=true;
            await runner.Run(chat,"다시",[],false,store.DirectoryPath,store.Save,default);
            if(chat.Status!="중지됨" || api.Calls!=3)throw new Exception("Streamed quota failure not stopped");
            chat.Coordinator=new("codex:gpt-6.2-sol","Codex · Sol");
            await runner.Run(chat,"지휘 인계",[],false,store.DirectoryPath,store.Save,default);
            var id=chat.NeonSession;
            if(chat.Status!="완료" || chat.Messages.Last().Text!="Codex received handoff" || string.IsNullOrEmpty(id))throw new Exception("Codex handoff: "+chat.Messages.Last().Text);
            await runner.Run(chat,"한 번 더",[],false,store.DirectoryPath,store.Save,default);
            if(chat.Status!="완료" || chat.Messages.Last().Text!="Codex resumed" || chat.NeonSession!=id || api.Calls!=3)throw new Exception("Codex resume: "+chat.Messages.Last().Text);
            Console.WriteLine("PASS API and Codex leaders, HTTP and stream quota stop, cross-provider handoff and thread resume");
        }
        finally {Environment.SetEnvironmentVariable("NEON_WORKBENCH_CODEX",previous);}
    }
}
