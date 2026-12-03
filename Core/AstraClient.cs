using System.Text;


namespace LocalWorkbench.Core;

internal static class AttachmentText
{
    internal static async Task<string> Describe(Attachment file,CancellationToken ct)
    {
        if (!file.Mime.StartsWith("text/",StringComparison.Ordinal))
            return $"{file.Name} — 로컬 첨부 경로: {file.Path}. 바이너리 파일의 내용은 확인 가능한 경우만 보고하세요.";
        using var reader=new StreamReader(file.Path,Encoding.UTF8,detectEncodingFromByteOrderMarks:true);
        char[] buffer=new char[24001];
        var n=await reader.ReadBlockAsync(buffer,ct);
        return $"{file.Name}\n"+new string(buffer,0,Math.Min(n,24000))+(n>24000?"\n[앞 24,000자만 포함]":"");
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
            else items.Add(new {type="text",text=await AttachmentText.Describe(f,ct)});
        return items.ToArray();
    }
}
