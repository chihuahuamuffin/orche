using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class ParallelRuns
{
    private static readonly string[] Names=["alpha","beta","gamma"];
    private static string Scenario=>Environment.GetEnvironmentVariable("ORCHE_TEST_SCENARIO")!;
    private static bool EditScenario=>Scenario is "edits" or "merge-conflict" or "resume-edits";
    private static string State=>Environment.GetEnvironmentVariable("ORCHE_TEST_STATE")!;
    private static void Emit(object value)=>Console.WriteLine(JsonSerializer.Serialize(value));
    private static void Require(bool ok,string message){if(!ok)throw new Exception(message);}
    public static async Task Provider(string[] args)
    {
        Console.InputEncoding=Console.OutputEncoding=new UTF8Encoding(false);
        if(args[0]=="exec")
        {
            var prompt=await Console.In.ReadToEndAsync();
            var name=prompt.Split('\n')[0].Trim();
            if(Scenario=="worker-judgment" && name=="recheck")
            {
                Emit(new {type="item.completed",item=new {type="agent_message",text="evidence-recheck"}});
                return;
            }
            if(Scenario=="single-hard" && name=="one")
            {
                Emit(new {type="item.completed",item=new {type="agent_message",text="one verified result"}});
                return;
            }
            if(name is "integrate-proposals" or "check-integrated")
            {
                Require(Environment.CurrentDirectory==State,"integration must run in the real workspace");
                var manifest=name=="integrate-proposals"?JsonNode.Parse(prompt.Split('\n')[^1])!.AsArray():new JsonArray();
                var applied=new List<string>();
                var conflicts=new List<object>();
                foreach(var n in Names)
                {
                    var path=Path.Combine(State,n+".txt");
                    if(name=="integrate-proposals")
                    {
                        var proposal=manifest.Single(j=>(string?)j!["Title"]==n)!;
                        string proposalId=(string)proposal["Id"]!;
                        Require(File.ReadAllText(path)=="original","parallel worker changed source");
                        if(Scenario=="merge-conflict" && n=="gamma"){conflicts.Add(new {id=proposalId,reason="local conflict"});continue;}
                        File.Copy(Path.Combine((string)proposal["StagingDirectory"]!,"after",n+".txt"),path,true);
                        applied.Add(proposalId);
                    }
                    Require(File.ReadAllText(path)=="prepared-"+n,"missing worker edit");
                }
                Emit(new {type="thread.started",thread_id=Guid.NewGuid().ToString("N")});
                string answer=name=="integrate-proposals"?JsonSerializer.Serialize(new {report="integrated",applied,conflicts}):"""{"report":"checked","checks":[{"criterion":"files","status":"pass","evidence":"all three matched"}]}""";
                Emit(new {type="item.completed",item=new {type="agent_message",text=answer}});
                Emit(new {type="turn.completed"});return;
            }
            Require(Names.Contains(name),"unexpected worker brief");
            string session=Guid.NewGuid().ToString("N");
            // PM UI fixtures run several assignments with the same worker names concurrently.
            string marker=Scenario=="pm-board"?name+"-"+Environment.ProcessId:name;
            File.WriteAllText(Path.Combine(State,marker+".started"),Environment.ProcessId.ToString());
            Emit(new {type="thread.started",thread_id=session});
            Emit(new {type="item.started",item=new {type="command_execution"}});
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(Scenario=="pm-board"?240:25));
            // A sequential implementation can never pass this barrier.
            while(Directory.GetFiles(State,"*.started").Length<3)await Task.Delay(20,timeout.Token);
            if(EditScenario)
            {
                Require(Environment.CurrentDirectory!=State && File.ReadAllText(name+".txt")=="original","missing isolated input");
                File.WriteAllText(name+".txt","prepared-"+name);
            }
            if(Scenario=="cancel" || Environment.GetEnvironmentVariable("ORCHE_TEST_GATE")=="1")
                while(!File.Exists(Path.Combine(State,"release")) && !File.Exists(Path.Combine(State,name+".release")))
                    await Task.Delay(25,timeout.Token);
            if(name=="beta" && Scenario is "partial" or "worker-judgment"){Emit(new {type="turn.failed",error=new {message="beta failure"}});return;}
            if(name=="gamma")await Task.Delay(350);
            string report="evidence-"+name;
            if(RoutingCases.Mixed && name=="beta")report=JsonSerializer.Serialize(new {report,checks=new[]{new {criterion="check",status="pass",evidence="read"}}});
            if(Scenario=="conflict")report=JsonSerializer.Serialize(new {report,checks=new[]{new {criterion="shared",status=name=="alpha"?"fail":"pass",evidence=name}}});
            Emit(new {type="item.completed",item=new {type="agent_message",text=report}});
            Emit(new {type="turn.completed"});
            return;
        }
        int turn=0;
        string level="high",acpSession="leader";
        bool initialized=false;
        while(await Console.In.ReadLineAsync() is string line)
        {
            var req=JsonNode.Parse(line)!;
            if(RoutingCases.AnswerRuleExtraction(req))continue;
            var id=(int)req["id"]!;
            if(Scenario=="default-reset")
            {
                if((string?)req["method"]=="session/new"){level="high";acpSession="default-probe";}
                if((string?)req["method"]=="session/load")
                {
                    Require((string?)req["params"]?["sessionId"]=="leader","lost the existing coordinator history");
                    level="medium";acpSession="leader";
                }
            }
            if((string?)req["method"]=="session/set_config_option")
            {
                Require((string?)req["params"]?["configId"]=="thought_level" && (string?)req["params"]?["sessionId"]==acpSession,"wrong ACP effort target");
                level=(string)req["params"]!["value"]!;
            }
            object result=new {sessionId=acpSession,configOptions=new[]{new {id="model",currentValue="gemini-4-neon"},new {id="thought_level",currentValue=level}}};
            if((string?)req["method"]=="initialize")
            {
                Require(!initialized,"initialized the same ACP connection twice");initialized=true;
                result=new {agentCapabilities=new {loadSession=true}};
            }
            if((string?)req["method"]=="session/prompt")
            {
                string incoming=(string)req["params"]!["prompt"]![0]!["text"]!;
                object decision;
                if(Scenario=="pm-board" && (incoming.Contains("새 사용자 요청:") || incoming.StartsWith("ORCHE_PM_CHECK") ||
                    incoming.StartsWith("ORCHE_ACTIVE_TURNS") || incoming.StartsWith("ORCHE_WORKER_PERMISSION")))
                    Require(incoming.Contains("질문의 전제를 증거로 취급하지 말고") && incoming.Contains("새로운 근거가 생겼을 때만"),
                        "coordinator request is missing the shared judgment guidance");
                if(Scenario=="efforts")Require(level=="medium","coordinator prompt did not use the selected effort");
                if(incoming.StartsWith("ORCHE_PM_CHECK"))
                {
                    var data=JsonNode.Parse(incoming.Split('\n')[^1])!;
                    var incidents=data["incidents"]!.AsObject();
                    var duties=data["duties"]!.AsArray();
                    PmIntervention Assess(KeyValuePair<string,JsonNode?> item)
                    {
                        if(data["approvalReview"]?[item.Key] is {} review)
                        {
                            if(File.Exists(Path.Combine(State,"prefer-alternative")))return new(item.Key,"redirect","USE_LOCAL_OUTPUT");
                            var rule=(string?)review["rules"]!.AsArray().FirstOrDefault()?["Id"];
                            return rule!=null?new(item.Key,"approve","현재 프로젝트에서 같은 git status 명령의 상태 조회만 요청했습니다.",rule)
                                :new(item.Key,"ask","등록된 승인 범위와 다른 명령입니다.");
                        }
                        if(Environment.GetEnvironmentVariable("ORCHE_TEST_PM_ASK")=="1" && (string?)item.Value?["Kind"]=="승인 대기")return new(item.Key,"ask","사용자 승인을 기다립니다.");
                        return (string?)item.Value?["Kind"]=="승인 대기"?new(item.Key,"redirect","USE_LOCAL_OUTPUT")
                            :new(item.Key,"retry","복구 경로로 재시도");
                    }
                    decision=new{summary=(string?)data["reason"]=="정기 점검"?"정기 점검 완료":"프로젝트 점검 결과",incidents=incidents.Select(Assess),
                        duties=duties.Select(d=>new{id=(string)d!["Id"]!,result="확인 조건 평가",task=(string?)data["reason"]=="사용자 요청"?"5000개 항목 이동 측정":null})};
                }
                else if(Scenario=="pm-board" && incoming.StartsWith("ORCHE_WORKER_PERMISSION"))
                    {
                    if(Environment.GetEnvironmentVariable("ORCHE_LEADER_REDIRECT_TEST")=="1")
                    {
                        await Task.Delay(9400);
                        decision=new{action="redirect",report="저장소 기록으로 확인할 수 있습니다.",message="USE_LOCAL_OUTPUT",strategy="read_only"};
                    }
                    else decision=new{action="ask_user",report="승인 필요"};
                }
                else if(Scenario=="pm-board" && incoming.Contains("USE_LOCAL_OUTPUT"))
                    decision=new{action="finish",report="승인 없이 대안 전달 확인"};
                else if(Scenario=="pm-board" && incoming.Contains("워커 보고 도착") && incoming.Contains("accept"))
                    decision=new{action="finish",report="자동 승인 결과 수신"};
                else if(Scenario=="pm-board" && incoming.Contains("워커 보고 도착") && incoming.Contains("decline"))
                    decision=new{action="finish",report="범위 밖 요청 거절 수신"};
                else if(Scenario=="pm-board" && incoming.Contains("위임범위테스트"))
                    decision=incoming.Contains("decline")?(object)new{action="finish",report="범위 밖 요청 거절 수신"}:
                        new{action="inspect",task="fixture-approval-different",report="다른 권한 요청"};
                else if(Scenario=="pm-board" && incoming.Contains("위임동작테스트"))
                    decision=incoming.Contains("accept")?(object)new{action="finish",report="자동 승인 결과 수신"}:
                        new{action="inspect",task="fixture-approval-allow",report="자동 승인 테스트 요청"};
                else if(Scenario=="pm-board" && incoming.Contains("승인경로테스트"))
                    decision=new{action="inspect",task="fixture-approval-deny",report="승인 경로 검증"};
                else if(Scenario=="pm-board" && incoming.Contains("일회보고테스트"))
                {
                    var target=System.Text.RegularExpressions.Regex.Match(incoming,"""[{]"Id":"([0-9a-f]{32})","Title":[^}]*?"current":false""");
                    decision=new{action="schedule_report",title="테스트 진척",query=target.Groups[1].Value,report="예약"};
                }
                else if(Scenario=="pm-board" && incoming.Contains("상시책임테스트"))
                    decision=new{action="duty",title="프레임 확인",task="이동 경로 변경 시",report="책임 등록"};
                else if(Scenario=="pm-board" && incoming.Contains("강제실패점검") && !incoming.Contains("복구 경로로 재시도"))
                    decision=new{action="blocked",report="빌드 출력 경로 확인 필요"};
                else if(Scenario=="pm-board" && incoming.Contains("복구 경로로 재시도"))
                    decision=new{action="reply",report="복구 확인 완료"};
                else if(Scenario=="pm-board" && incoming.Contains("당신은 프로젝트 PM입니다") && incoming.Contains("세 번째 배정에 새 지침을 전달해"))
                    decision=new{action="resume_session",query="third",task="THIRD_RESUME_SCOPE",report="세 번째 배정 재개"};
                else if(Scenario=="pm-board" && incoming.Contains("새 사용자 요청:\nthird\n") && incoming.Contains("THIRD_RESUME_SCOPE"))
                {
                    File.WriteAllText(Path.Combine(State,"third-resume-received"),"ok");
                    decision=new{action="reply",report="최초 배정과 재개 지시 수신"};
                }
                else if(Scenario=="pm-board" && incoming.Contains("당신은 프로젝트 PM입니다") && incoming.Contains("첫 번째 세션의 남은 일을 계속 맡겨"))
                {
                    Require(incoming.Contains("directory") && incoming.Contains("first"),"missing session directory");
                    decision=new{action="resume_session",query="first",report="기존 세션 재개"};
                }
                else if(Scenario=="pm-board" && incoming.Contains("당신은 프로젝트 PM입니다"))
                    decision=new{action="enqueue",report="네 작업을 배정했습니다.",tasks=new[]{"first","second","third","fourth"}.Select(title=>new{title,task=title})};
                else if(Scenario=="default-reset")
                {
                    Require(level=="high" && (string?)req["params"]?["sessionId"]=="leader","resumed the wrong level or session");
                    decision=new{action="reply",report="기본값으로 복원했습니다."};
                }
                else if(Scenario.StartsWith("permission-") && incoming.StartsWith("ORCHE_WORKER_PERMISSION"))
                {
                    Require(incoming.Contains("git status"),"permission command missing");
                    decision=Scenario=="permission-redirect"?(object)new{action="redirect",message="USE_LOCAL_OUTPUT",strategy="workspace_output"}:new{action="ask_user",report="사용자 승인이 필요합니다."};
                }
                else if(incoming.StartsWith("ORCHE_ACTIVE_TURNS"))decision=new{action="continue"};
                else if(++turn==1 && Scenario=="resume-apply")
                {
                    var proposalIds=JsonNode.Parse(incoming.Split('\n')[^1])!.AsArray().Select(j=>(string)j!["Id"]!).ToArray();
                    decision=new {action="integrate",report="남은 수정안 통합",task="integrate-proposals",proposalIds};
                }
                else if(Scenario=="resume-apply" && turn==2)decision=new {action="review",report="통합 검증",task="check-integrated"};
                else if(Scenario=="resume-apply")decision=new {action="finish",report="재개한 수정안을 검증했습니다."};
                else if(Scenario.StartsWith("permission-"))
                {
                    if(turn==1)decision=new{action="inspect",task=Scenario=="permission-redirect"?"fixture-approval-deny":"fixture-approval-allow",report="조사"};
                    else{Require(incoming.Contains(Scenario=="permission-redirect"?"USE_LOCAL_OUTPUT":"accept"),"worker did not receive decision");decision=new{action="finish",report="권한 판단 완료"};}
                }
                else if(Scenario=="single-hard")
                    decision=turn==1?(object)new {action="inspect",task="one",report="하나의 가설 추적",effort="xhigh"}:new{action="finish",report="단일 조사 완료"};
                else if(turn==1 && RoutingCases.Mixed)
                {
                    Require(incoming.Contains("이번 작업 모델의 지원 추론 강도: "+string.Join(", ",RoutingCases.Levels())),"missing first-plan capabilities");
                    decision=new {action="parallel",report="분담 계획",tasks=Names.Select(n=>new {title=n,task=n,
                        model=n=="alpha"?"gpt-6.2-sol":"gpt-6.2-astra",action=n=="beta"?"review":"inspect",effort=n=="alpha"?"low":n=="beta"?"medium":"xhigh",moonshot=n=="gamma"})};
                }
                else if(turn==1)
                    decision=new {action="parallel",report="분담 계획",criteria=EditScenario?new[]{new{id="files",kind="review",method="세 파일의 실제 내용 검사"}}:null,tasks=Names.Select((n,i)=>new {title=n,task=n,
                        action=Scenario is "overlap" or "readonly" || EditScenario?"edit":Scenario=="conflict"?"review":"inspect",
                        paths=new[]{Scenario=="overlap" && i<2?"same.cs":n+".txt"}})};
                else if(Scenario is "overlap" or "readonly")
                    decision=new {action="blocked",report="계획 거부 확인"};
                else if(turn==2)
                {
                    if(Scenario=="merge-conflict")File.WriteAllText(Path.Combine(State,"gamma.txt"),"user-edit");
                    foreach(var n in Names)Require(incoming.Contains(n=="beta" && Scenario is ("partial" or "worker-judgment")?"beta failure":"evidence-"+n),"missing child result "+n);
                    decision=Scenario=="worker-judgment"?(object)new {action="inspect",title="재확인",task="recheck",report="두 보고는 일치하지만 실패한 가설의 근거가 부족해 한 번 더 확인하겠습니다."}:
                        Scenario=="resume-edits"?(object)new {action="blocked",report="통합 보류"}:EditScenario?new {action="integrate",report="통합",task="integrate-proposals"}:
                        new {action="finish",report="세 결과를 종합했습니다."};
                }
                else if(Scenario=="edits" && turn==3)decision=new {action="review",report="검증",task="check-integrated"};
                else if(Scenario=="edits" && turn==4)decision=new {action="finish",report="변경과 검증을 종합했습니다."};
                else if(Scenario=="merge-conflict" && turn==3)decision=new {action="finish",report="잘못된 완료 시도"};
                else decision=new {action="blocked",report="미해결 근거가 남았습니다."};
                Emit(new {jsonrpc="2.0",method="session/update",@params=new {sessionId="leader",update=new {sessionUpdate="agent_message_chunk",
                    content=new {type="text",text=JsonSerializer.Serialize(decision)}}}});
                result=new {stopReason="end_turn"};
            }
            Emit(new {jsonrpc="2.0",id,result});
        }
    }

    internal static async Task Verify(string root)
    {
        string exe=Environment.ProcessPath!;
        string[] keys=["NEON_WORKBENCH_AGY","NEON_WORKBENCH_CODEX","ORCHE_TEST_SCENARIO","ORCHE_TEST_STATE"];
        var prior=keys.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            Environment.SetEnvironmentVariable(keys[0],exe);Environment.SetEnvironmentVariable(keys[1],exe);
            foreach(string scenario in new[]{"permission-redirect","permission-user","success","efforts","single-hard","auto-route","model-route","pinned-route","provider-route","freeform-route","retired-rule","correct-all","no-ultra","partial","cancel","readonly","overlap","conflict","edits","merge-conflict","resume-edits"})
            {
                var dir=Directory.CreateDirectory(Path.Combine(root,scenario)).FullName;
                Environment.SetEnvironmentVariable(keys[2],scenario);Environment.SetEnvironmentVariable(keys[3],dir);
                using var store=new ConversationStore(Path.Combine(dir,"state"));
                var chat=new Conversation{Project=dir};
                if(scenario=="model-route")chat.Worker=new(ModelList.AutoWorkerId,"자동");
                if(scenario=="pinned-route")chat.Worker=chat.Worker with {Effort=new("medium","Medium")};
                if(scenario=="provider-route")chat.UseProviderWorkerDefault=true;
                if(scenario=="efforts")
                {
                    chat.Coordinator=chat.Coordinator with {Effort=new("medium","Medium")};
                    chat.Worker=chat.Worker with {Effort=new("high","High")};
                }
                if(EditScenario)foreach(var n in Names)File.WriteAllText(Path.Combine(dir,n+".txt"),"original");
                using var token=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                bool partialVisible=false;
                void Save(Conversation c)
                {
                    store.Save(c);
                    var rows=c.Messages.FirstOrDefault(m=>m.Workers!=null)?.Workers;
                    if(rows==null)return;
                    partialVisible|=rows.Any(w=>w.Status=="완료") && rows.Any(w=>w.Status=="실행 중");
                    if(scenario=="cancel" && rows.All(w=>w.SessionId!=null))token.Cancel();
                }
                string prompt=scenario switch {
                    "freeform-route"=>"원인을 비교하고 마지막 검토 단계에서만 최고 단계인 울트라를 쓰도록 부탁할게",
                    "retired-rule"=>"아래는 폐기한 설정이니 적용하지 마.\n리뷰는 울트라로.\n현재 작업은 알아서 판단해.",
                    "correct-all"=>"리뷰는 울트라로. 아니다, 모두 low로.",
                    _=>RoutingCases.Mixed?"원인을 비교해. 리뷰는 울트라로":"통합 테스트"};
                if(scenario.StartsWith("permission-"))
                {
                    int clicks=0;
                    var control=new RunControl{AskPermission=(_,_)=>{clicks++;return Task.FromResult(new PermissionAnswer(true));}};
                    await new WorkbenchRunner().Run(chat,prompt,[],false,store.DirectoryPath,Save,token.Token,control:control);
                    string previous=store.PriorCases(dir,"next","inspect / 명령 실행 / git status / 범위 미분류");
                    Require(chat.Status=="완료" && clicks==(scenario=="permission-user"?1:0) && previous.Contains("워커 보고 도착") &&
                        previous.Contains("검증 미관찰") && (scenario!="permission-redirect" || previous.Contains("USE_LOCAL_OUTPUT")),"approval route or case outcome: "+chat.Messages.Last().Text+" / "+previous);
                    Console.WriteLine("PASS "+scenario);continue;
                }
                await new WorkbenchRunner().Run(chat,prompt,[],scenario!="readonly",store.DirectoryPath,Save,token.Token);
                var saved=store.Load().Single();
                var children=saved.Messages.SingleOrDefault(m=>m.Workers!=null)?.Workers??[];
                if(scenario=="single-hard")
                {
                    Require(saved.Status=="완료" && children.Length==0 && saved.Messages.Single(m=>m.WorkerId!=null).Model?.Effort?.Id=="xhigh","single worker did not get selected effort");
                    Console.WriteLine("PASS single hard investigation uses one xhigh worker");continue;
                }
                if(scenario=="no-ultra")
                {
                    Require(saved.Messages.Last().Text.Contains("ultra") && children.Length==0 && !Directory.EnumerateFiles(dir,"*.started").Any(),"unsupported user effort must not dispatch");
                    Console.WriteLine("PASS unsupported explicit review effort is reported before launch");continue;
                }
                string expected=RoutingCases.Mixed || scenario is "success" or "efforts" or "edits"?"완료":scenario=="cancel"?"중지됨":"미해결";
                Require(saved.Status==expected,$"{scenario}: {saved.Status} {saved.Messages.Last().Text}");
                if(scenario is "readonly" or "overlap")
                    Require(children.Length==0 && !Directory.EnumerateFiles(dir,"*.started").Any(),"invalid group launched");
                else
                {
                    Require(children.Length==3 && children.Select(w=>w.SessionId).Distinct().Count()==3 && children.All(w=>w.SessionId!=null),"distinct durable sessions");
                    if(scenario=="cancel")Require(children.All(w=>w.Status=="중지됨"),"cancel did not stop every session");
                    else Require(partialVisible && saved.Messages.Count(m=>children.Any(j=>j.Id==m.WorkerId))==3 && children.All(w=>w.Status is "완료" or "실패"),"incomplete child results");
                }
                if(scenario=="efforts")
                {
                    Require(saved.Coordinator.Effort?.Id=="medium" && saved.Worker.Effort?.Id=="high","per-role settings not persisted");
                    Environment.SetEnvironmentVariable(keys[2],"default-reset");
                    saved.Coordinator=ModelChoice.DefaultCoordinator;saved.RestoreCoordinatorDefault=true;
                    await new WorkbenchRunner().Run(saved,"기본값으로 계속",[],false,store.DirectoryPath,store.Save,token.Token);
                    Require(saved.Status=="완료" && !saved.RestoreCoordinatorDefault,"failed to restore provider default");
                }
                if(RoutingCases.Mixed)
                {
                    string reviewEffort=scenario switch {"retired-rule"=>"medium","correct-all"=>"low",_=>"ultra"};
                    Require(children.Single(j=>j.Title=="beta").AssignedModel?.Effort?.Id==reviewEffort &&
                        children.Single(j=>j.Title=="gamma") is { Moonshot:true, Optional:true } &&
                        saved.Messages.Any(m=>m.WorkerTitle=="문샷 · gamma") &&
                        saved.Messages.Any(m=>m.IsReviewReport && m.Model?.Effort?.Id==reviewEffort),"routing metadata not preserved");
                }
                if(scenario=="merge-conflict")Require(children.Count(j=>j.MergeStatus=="applied")==2 && children.Single(j=>j.Title=="gamma").MergeStatus=="conflict" && File.ReadAllText(Path.Combine(dir,"gamma.txt"))=="user-edit","partial merge lost");
                if(scenario=="resume-edits")
                {
                    Require(children.All(j=>j.MergeStatus=="pending"),"missing pending proposals");
                    Environment.SetEnvironmentVariable(keys[2],"resume-apply");
                    await new WorkbenchRunner().Run(saved,"이어서 통합",[],true,store.DirectoryPath,store.Save,token.Token);
                    var resumed=store.Load().Single();
                    Require(resumed.Status=="완료" && resumed.Messages.SelectMany(m=>m.Workers??[]).All(j=>j.MergeStatus=="applied"),"restart did not integrate the original proposals");
                }
                Console.WriteLine("PASS parallel "+scenario);
            }
        }
        finally{for(int i=0;i<keys.Length;i++)Environment.SetEnvironmentVariable(keys[i],prior[i]);}
    }
}
