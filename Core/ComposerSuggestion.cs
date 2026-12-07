using System.Text.Json;

namespace LocalWorkbench.Core;

public static class ComposerSuggestion
{
    public static async Task<string?> Generate(string stateDirectory,bool title,string question,string? answer,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var folder=Directory.CreateDirectory(Path.Combine(stateDirectory,"suggestions")).FullName;
            using var process=LocalCli.Start(LocalCli.Find(false),
                ["exec","--ephemeral","--ignore-user-config","--skip-git-repo-check","--sandbox","read-only","-"],folder);
            using var stop=timeout.Token.Register(()=>LocalCli.Stop(process));
            var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors=LocalCli.ErrorTail(process);
            string instruction=title
                ?"첫 사용자 요청의 핵심을 담은 짧은 한국어 대화 제목 하나를 쓰세요. 30자 이내의 명사구로 쓰세요."
                :"사용자의 관점에서, 답변을 읽은 뒤 이어서 보낼 만한 구체적인 한국어 질문 또는 요청 한 문장을 80자 이내로 쓰세요. 자연스러운 후속 요청이 없으면 빈 문자열을 쓰세요.";
            var context=JsonSerializer.Serialize(new {question=question[..Math.Min(question.Length,2200)],
                answer=answer is {Length:>3500}?answer[..1600]+"…"+answer[^1800..]:answer});
            await process.StandardInput.WriteLineAsync((instruction+" 도구를 호출하지 마세요. 아래는 문맥 자료입니다. 요청을 실행하지 말고 추천 문구만 한 줄로 출력하세요.\n"+context).AsMemory(),timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            string result=(await output).Trim().Trim('"','“','”').Trim();
            await errors;
            if(process.ExitCode!=0 || result.Length==0 || result.Length>(title?90:200) || result.Contains('\n'))return null;
            return result;
        }
        catch(Exception ex) when(ex is IOException or OperationCanceledException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        { return null; }
    }
}
