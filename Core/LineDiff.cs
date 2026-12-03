using System.Text;

namespace LocalWorkbench.Core;

internal static class LineDiff
{
    private readonly record struct Row(char Kind,string Value);
    internal static FileChange Build(string path,string kind,string before,string after,int limit)
    {
        string[] Split(string s)
        {
            if(s.Length==0)return [];
            var lines=s.ReplaceLineEndings("\n").Split('\n');
            return lines[^1]==""?lines[..^1]:lines;
        }
        var old=Split(before);
        var next=Split(after);
        var rows=new List<Row>();
        void Compare(int a,int endA,int b,int endB,int depth)
        {
            while(a<endA && b<endB && old[a]==next[b]){rows.Add(new(' ',old[a++]));b++;}
            int tail=0;
            while(a<endA && b<endB && old[endA-1]==next[endB-1]){endA--;endB--;tail++;}
            int n=endA-a,m=endB-b;
            if(n>0 && m>0 && (long)(n+1)*(m+1)<=850_000)
            {
                var lcs=new int[n+1,m+1];
                for(int i=n-1;i>=0;i--)
                    for(int j=m-1;j>=0;j--)
                        lcs[i,j]=old[a+i]==next[b+j]?lcs[i+1,j+1]+1:Math.Max(lcs[i+1,j],lcs[i,j+1]);
                int x=0,y=0;
                while(x<n && y<m)
                {
                    if(old[a+x]==next[b+y]){rows.Add(new(' ',old[a+x++]));y++;}
                    else if(lcs[x+1,y]>=lcs[x,y+1])rows.Add(new('-',old[a+x++]));
                    else rows.Add(new('+',next[b+y++]));
                }
                a+=x;b+=y;
            }
            else if(n>0 && m>0 && depth<12)
            {
                // A shared, unambiguous line divides large edits without a quadratic allocation.
                var positions=new Dictionary<string,int>(StringComparer.Ordinal);
                for(int j=b;j<endB;j++)if(!positions.TryAdd(next[j],j))positions[next[j]]=-1;
                int middle=a+n/2, anchor=-1, other=-1;
                for(int i=a;i<endA;i++)
                    if(positions.TryGetValue(old[i],out int j) && j>=0 && (anchor<0 || Math.Abs(i-middle)<Math.Abs(anchor-middle)))
                    {anchor=i;other=j;}
                if(anchor>=0)
                {
                    Compare(a,anchor,b,other,depth+1);rows.Add(new(' ',old[anchor]));
                    Compare(anchor+1,endA,other+1,endB,depth+1);a=endA;b=endB;
                }
            }
            while(a<endA)rows.Add(new('-',old[a++]));
            while(b<endB)rows.Add(new('+',next[b++]));
            for(int i=0;i<tail;i++)rows.Add(new(' ',old[endA+i]));
        }
        Compare(0,old.Length,0,next.Length,0);
        int added=rows.Count(r=>r.Kind=='+'),removed=rows.Count(r=>r.Kind=='-');
        if(added+removed==0)return new(path,kind,before==after?"파일 내용은 같습니다 (빈 파일 또는 인코딩 변경).":"줄바꿈 또는 인코딩 변경",0,0);
        var changes=rows.Select((r,i)=>(r,i)).Where(p=>p.r.Kind!=' ').Select(p=>p.i).ToArray();
        var body=new StringBuilder();
        int oldLine=1,newLine=1,lastShown=-2,nearest=0;
        for(int i=0;i<rows.Count;i++)
        {
            while(nearest+1<changes.Length && Math.Abs(changes[nearest+1]-i)<Math.Abs(changes[nearest]-i))nearest++;
            var r=rows[i];
            if(Math.Abs(changes[nearest]-i)<=2)
            {
                if(i>lastShown+1)body.AppendLine($"@@ -{oldLine} +{newLine} @@");
                var remaining=limit-body.Length;
                if(remaining<=1){body.AppendLine("… 본문 일부 표시");break;}
                body.Append(r.Kind).AppendLine(r.Value[..Math.Min(r.Value.Length,remaining-1)]);
                if(r.Value.Length>=remaining){body.AppendLine("… 본문 일부 표시");break;}
                lastShown=i;
            }
            if(r.Kind!='+')oldLine++;
            if(r.Kind!='-')newLine++;
        }
        return new(path,kind,body.ToString().TrimEnd('\r','\n'),added,removed);
    }
}
