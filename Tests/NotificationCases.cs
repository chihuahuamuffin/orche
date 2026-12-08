using LocalWorkbench.Core;

internal static class NotificationCases
{
    internal static void Verify()
    {
        var chat=new Conversation{Project="old-project",Title="어제의 대화",Messages=[new("나","요청","첫 요청")]};
        void Expect(ChatLine outcome,string prose,string title,string body)
        {
            chat.Messages.Add(outcome);
            if(ResultNotification.Format(chat,prose)!=(title,body))throw new Exception("잘못된 알림: "+ResultNotification.Format(chat,prose));
        }
        var sourceChat=new Conversation{UnreadResultTag="unread"};
        var final=new ChatLine("리더","최종 보고","검증 완료"){PmUnread=true};
        sourceChat.Messages.Add(final);
        var manager=new Conversation{Board=new(),UnreadResultTag="pm"};
        var copiedReport=new ChatLine("실행기","작업 완료","검증 완료"){PmUnread=true,PmSessionIds=[sourceChat.Id],PmSourceMessageKey=final.NavigationKey};
        manager.Messages.Add(copiedReport);
        manager.Messages.Add(new("실행기","작업 시작","작업 시작"){PmUnread=true});
        if(Conversation.UnreadAttention([manager,sourceChat])!=(true,1))throw new Exception("Mirrored mention must count once.");
        final.PmUnread=copiedReport.PmUnread=false;
        if(Conversation.UnreadAttention([manager,sourceChat])!=(true,0))throw new Exception("Ordinary activity should only mark the title.");
        void Ask(string text)=>chat.Messages.Add(new("나","요청",text));
        ChatLine Report(string kind,string text,ReportPreview? preview=null)=>new("Neon",kind,text){Model=ModelChoice.DefaultCoordinator,Notification=preview};

        Ask("37 곱하기 89는?");
        Expect(Report("직접 답변","**3,293**입니다."),"3,293입니다.","37 곱하기 89는?","3,293입니다.");
        Ask("CL 231542 리뷰해봐");
        const string finding="패킷 목록 갱신에서 널 참조 가능성 1건을 찾았습니다.";
        string review="리뷰했습니다. "+finding;
        Expect(Report("최종 보고",review,new(finding,null)),review,"CL 231542 리뷰해봐",finding);
        const string question="파일 3개를 체크아웃할까요?";
        const string reason="패킷 모니터 수정안을 반영하려면 Perforce 체크아웃이 필요합니다.";
        string blocked=question+" "+reason;
        Expect(Report("미해결 보고",blocked,new(reason,question)),blocked,question,reason);
        Expect(Report("미해결 보고",blocked),blocked,question,reason);
        chat.Messages.Add(Report("미해결 보고","### "+question+"\n\n"+reason,new(reason,null)));
        if(ResultNotification.Format(chat,question+"\n\n"+reason,reason)!=(question,reason))
            throw new Exception("제목으로 작성된 확인 질문을 알림에서 누락했습니다.");
        Expect(Report("미해결 보고",reason,new("꾸며 낸 결과","원본을 삭제할까요?")),reason,"CL 231542 리뷰해봐",reason);
        chat.Messages.Add(new("나","추가 지시","실패 원인도 알려줘"));
        Expect(new("실행기","오류","실행 중단\n로그인이 만료됐습니다."),"실행 중단\n로그인이 만료됐습니다.","실패 원인도 알려줘","로그인이 만료됐습니다.");
        chat.Messages.Add(new("나","요청","",Files:[new("화면.png","private/path","image/png")]));
        Expect(Report("직접 답변","자료를 확인했습니다."),"자료를 확인했습니다.","화면.png","자료를 확인했습니다.");
        Ask(new string('가',62)+"🎵 더 긴 질문");
        Expect(Report("직접 답변","답"),"답",new string('가',62)+"…","답");
        var source=Report("최종 보고","검증 완료");
        var mirror=new ChatLine("실행기","완료","검증 완료"){PmSourceMessageKey=source.NavigationKey,PmSessionIds=[chat.Id],PmUnread=true};
        var other=mirror with {PmSessionIds=["another-child"]};
        var pm=new Conversation{Messages=[mirror,other],UnreadResultTag="pending"};
        pm.ReadReportsFrom(chat.Id,[source]);
        if(mirror.PmUnread || !source.SourceRead || !other.PmUnread || pm.UnreadResultTag==null)throw new Exception("원본에서 읽은 결과만 해제해야 합니다.");
        pm.ReadReportsFrom("another-child",[source]);
        if(pm.UnreadResultTag!=null)throw new Exception("마지막 PM 배지가 남았습니다.");
        Console.WriteLine("PASS matching child report clears its PM mirror and preserves unrelated badges");
        Console.WriteLine("PASS notification titles use the latest request, decision questions and grounded report previews");
    }
}
