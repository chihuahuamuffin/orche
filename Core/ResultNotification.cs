using System.Globalization;
using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

public static class ResultNotification
{
    public static (string Title,string Body) Format(Conversation chat,string plainText,string? prose=null)
    {
        var request=chat.Messages.LastOrDefault(m=>m.IsRequest || m.Author=="나" && m.Kind=="추가 지시");
        var subject=OneLine(request?.Text);
        if(subject.Length==0 && request?.Files is {Length:>0} files)
            subject=files[0].Name+(files.Length>1?$" 외 {files.Length-1}개":"");
        if(subject.Length==0)subject="작업 요청";

        var outcome=chat.Messages.Last();
        if(outcome.Kind=="일회성 진척 보고")return (Clip(outcome.Text.Split('\n')[0],63),Clip(OneLine(string.Join(" ",outcome.Text.Split('\n').Skip(1))),220));
        if(outcome.Kind=="PM 확인 필요")return (Clip(chat.Title+" · 확인 필요",63),Clip(OneLine(plainText),220));
        var sentences=Sentences(prose??plainText);
        string visibleText=OneLine(plainText);
        // Only display a model-selected excerpt if it occurs in the actual reply.
        string? Excerpt(string? selected)
        {
            string text=OneLine(selected);
            return text.Length>0 && visibleText.Contains(text,StringComparison.Ordinal)?text:null;
        }
        string? question=null;
        if(outcome.Kind=="미해결 보고" && outcome.Model!=null)
            question=Excerpt(outcome.Notification?.Question) ?? Sentences(plainText)
                .LastOrDefault(s=>s!=subject && (s.EndsWith('?') || s.EndsWith('？')));

        string? body=Excerpt(outcome.Notification?.Summary);
        if(question!=null && body!=null)body=body.Replace(question,"",StringComparison.Ordinal).Trim();
        if(string.IsNullOrWhiteSpace(body))
        {
            // Runner errors put the stage on the first line and the cause on the next.
            if(outcome.Kind=="오류")body=outcome.Text.Split('\n',2).ElementAtOrDefault(1)?.Split('\n')[0].Trim();
            if(string.IsNullOrWhiteSpace(body))body=sentences.FirstOrDefault(s=>s!=question);
        }
        body=string.IsNullOrWhiteSpace(body)?(question==null?visibleText:subject):body;
        return (Clip(question??subject,63),Clip(body,220));
    }

    private static IEnumerable<string> Sentences(string text)=>Regex.Split(text.Trim(),@"[\r\n]+|(?<=[.!?。！？])\s+")
        .Select(s=>s.TrimStart('•',' ').Trim()).Where(s=>s.Length>0);

    private static string OneLine(string? value)=>Regex.Replace(value??"", @"[\s\p{Cc}]+"," ").Trim();

    private static string Clip(string text,int limit)
    {
        text=OneLine(text);
        if(text.Length<=limit)return text;
        var end=StringInfo.ParseCombiningCharacters(text).Last(i=>i<limit);
        return text[..end].TrimEnd()+"…";
    }
}
