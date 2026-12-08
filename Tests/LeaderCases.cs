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
        public bool ReadAttachment;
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
            if(ReadAttachment)
            {
                var last=body["input"]!.AsArray()[^1]!["content"]!.AsArray();
                string prompt=last[0]!["text"]!.GetValue<string>();
                if(Calls==1 && (!last[1]!["text"]!.GetValue<string>().Contains("packet.txt") || last.ToString().Contains("END-PACKET")))
                    throw new Exception("API preview did not stop at the page boundary");
                if(Calls==2 && !prompt.Contains("END-PACKET"))throw new Exception("Missing last page in API input");
                if(Calls>2)throw new Exception("Repeated page read");
                string answer=Calls==1?"""{"action":"read_attachment","query":"packet.txt","page":2,"report":"끝 확인"}""":
                    """{"action":"reply","report":"END-PACKET 확인"}""";
                var delta=JsonSerializer.Serialize(new {type="response.output_text.delta",delta=answer});
                return new(HttpStatusCode.OK){Content=new StringContent("data: "+delta+"\n\ndata: {\"type\":\"response.completed\"}\n\n")};
            }
            var events=StreamDenied?new[]{"""{"type":"response.failed","response":{"error":{"code":"credit_balance_exhausted"}}}"""}:
                new[]{JsonSerializer.Serialize(new {type="response.output_text.delta",delta=JsonSerializer.Serialize(new {action="reply",report="작업을 기억합니다.",noteOps=new[]{new {op="upsert",scope="project",id="shared-insight",text="Prior observation"}}})}),"""{"type":"response.completed"}"""};
            return new(HttpStatusCode.OK){Content=new StringContent(string.Join("\n\n",events.Select(e=>"data: "+e)),Encoding.UTF8,"text/event-stream")};
        }
    }
    public static async Task VerifyAttachment(string root,ConversationStore store)
    {
        if(TextAttachment.ShouldAttach(new string('가',3999)) || !TextAttachment.ShouldAttach(new string('가',4000)) ||
           TextAttachment.ShouldAttach(string.Join("\r\n",Enumerable.Repeat("줄",79))) ||
           !TextAttachment.ShouldAttach(string.Join("\n",Enumerable.Repeat("줄",80))))throw new Exception("Paste threshold");
        var source=new string('가',23999)+"🐕END-PACKET";
        if(TextAttachment.Page(source,1)+TextAttachment.Page(source,2)!=source)throw new Exception("Page boundary");
        var file=new Attachment("로그.txt",Path.Combine(root,"packet.txt"),"text/plain");
        await File.WriteAllTextAsync(file.Path,source);
        var worker=JsonSerializer.SerializeToNode(await AstraClient.Input("끝 확인",[file],default))!;
        var preview=worker[1]!["text"]!.GetValue<string>();
        if(!preview.Contains(file.Path) || !(await File.ReadAllTextAsync(file.Path)).EndsWith("END-PACKET"))
            throw new Exception("Worker attachment source");
        var api=new FakeApi{ReadAttachment=true};using var http=new HttpClient(api);
        var chat=new Conversation{Project=root,Coordinator=new("api:chat-latest","API")};
        await new WorkbenchRunner(()=>"test-key",http).Run(chat,"remember-blue 자료 끝 확인",[file],false,store.DirectoryPath,_=>{},default);
        if(api.Calls!=2 || chat.Messages.Last().Text!="END-PACKET 확인")throw new Exception("Attachment page request: "+chat.Messages.Last().Text);
        Console.WriteLine("PASS paste boundaries, full worker source and API leader last-page request");
    }
    public static async Task Verify(string root)
    {
        var previous=Environment.GetEnvironmentVariable("NEON_WORKBENCH_CODEX");
        Environment.SetEnvironmentVariable("NEON_WORKBENCH_CODEX",Environment.ProcessPath);
        try
        {
            using var store=new ConversationStore(Path.Combine(root,"leaders"));
            await VerifyAttachment(root,store);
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
