using System.Text;


namespace LocalWorkbench.Core;

internal static class AttachmentText
{
    internal static async Task<string> Describe(Attachment file,CancellationToken ct,bool local=false)
    {
        if (!file.Mime.StartsWith("text/",StringComparison.Ordinal))
            return $"{file.Name} — 로컬 첨부 경로: {file.Path}. 바이너리 파일의 내용은 확인 가능한 경우만 보고하세요.";
        var text=await File.ReadAllTextAsync(file.Path,ct);
        int pages=TextAttachment.PageCount(text);
        if(pages==1)return file.Name+"\n"+text;
        var source=local?" · 읽기 전용 원문 경로: "+file.Path:"";
        return $"{file.Name} · 첨부 ID {Path.GetFileName(file.Path)} · 1/{pages}쪽{source}\n"+TextAttachment.Page(text,1);
    }
}

internal sealed record WorkerAnswer(string Session,string Report,List<CommandReceipt> Commands);


internal static class AstraClient
{
    internal static async Task<object[]> Input(string message,IReadOnlyList<Attachment> files,CancellationToken ct)
    {
        var items=new List<object>{new {type="text",text=message}};
        foreach(var f in files)
            if(f.IsImage)items.Add(new {type="localImage",path=f.Path});
            else items.Add(new {type="text",text=await AttachmentText.Describe(f,ct,local:true)});
        return items.ToArray();
    }
}
