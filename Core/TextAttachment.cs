using System.Text;

namespace LocalWorkbench.Core;

public static class TextAttachment
{
    public const int PageSize=24000;

    public static bool ShouldAttach(string text)
    {
        int characters=0,lines=1;
        bool previousCr=false;
        foreach(var rune in text.EnumerateRunes())
        {
            if(++characters>=4000)return true;
            if(rune.Value=='\r' || (rune.Value=='\n' && !previousCr))
                if(++lines>=80)return true;
            previousCr=rune.Value=='\r';
        }
        return false;
    }

    public static int PageCount(string text)=>Math.Max(1,(text.Length+PageSize-1)/PageSize);

    public static string Page(string text,int page)
    {
        int Boundary(int index)
        {
            int pos=Math.Min(text.Length,index*PageSize);
            return pos>0 && pos<text.Length && char.IsLowSurrogate(text[pos]) && char.IsHighSurrogate(text[pos-1])?pos-1:pos;
        }
        if(page<1 || page>PageCount(text))throw new ArgumentOutOfRangeException(nameof(page));
        return text[Boundary(page-1)..Boundary(page)];
    }
}
