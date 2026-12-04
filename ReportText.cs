using Markdig;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Run = Microsoft.UI.Xaml.Documents.Run;
using Microsoft.UI.Xaml.Media;

namespace LocalWorkbench;

// Truncate the displayed text after parsing so a folded report still has balanced formatting.
internal sealed class ReportText
{
    [Flags]
    private enum Style { Normal=0, Strong=1, Italic=2, Code=4, Heading=8 }
    private readonly List<(string Text,Style Style)> parts=[];
    private readonly List<(Block Block,int Start,int End)> blocks=[];
    private static readonly FontFamily Mono=new("Consolas");
    private static readonly MarkdownPipeline Pipeline=BuildPipeline();
    public string Plain { get; }
    public string PreviewText
    {
        get
        {
            var prose=string.Concat(parts.Where(p=>!p.Style.HasFlag(Style.Heading)).Select(p=>p.Text)).Trim();
            return prose.Length>0?prose:Plain;
        }
    }

    private static MarkdownPipeline BuildPipeline()
    {
        var builder=new MarkdownPipelineBuilder();
        builder.InlineParsers.Replace<EmphasisInlineParser>(new KoreanEmphasisParser());
        return builder.Build();
    }

    // A closing ** can follow a backtick or parenthesis immediately before a Korean particle.
    private sealed class KoreanEmphasisParser : EmphasisInlineParser
    {
        public override bool Match(InlineProcessor processor,ref StringSlice slice)
        {
            char previous=slice.Start>0?slice.Text[slice.Start-1]:'\0';
            bool matched=base.Match(processor,ref slice);
            if(matched && processor.Inline is EmphasisDelimiterInline {DelimiterChar:'*',DelimiterCount:2} delimiter
                && slice.CurrentChar is >= '가' and <= '힣' && (char.IsPunctuation(previous) || char.IsSymbol(previous)))
                delimiter.Type|=DelimiterType.Close;
            return matched;
        }
    }

    public ReportText(string source)
    {
        int offset=0;
        void Add(string text,Style style=Style.Normal)
        {
            if(text.Length!=0){parts.Add((text,style));offset+=text.Length;}
        }
        void InlineText(Inline inline,Style style)
        {
            switch(inline)
            {
                case LiteralInline literal: Add(literal.Content.ToString(),style);break;
                case CodeInline code: Add(code.Content,style|Style.Code);break;
                case LineBreakInline: Add("\n");break;
                case HtmlEntityInline entity: Add(entity.Transcoded.ToString(),style);break;
                case AutolinkInline link: Add(link.Url,style);break;
                case ContainerInline container:
                    if(container is EmphasisInline emphasis)
                    {
                        if(emphasis.DelimiterCount>=2)style|=Style.Strong;
                        if(emphasis.DelimiterCount%2!=0)style|=Style.Italic;
                    }
                    foreach(var child in container)InlineText(child,style);
                    if(container is LinkInline {Url:{Length:>0} url, IsAutoLink:false})Add(" ("+url+")",style);
                    break;
                default: Add(source.Substring(inline.Span.Start,inline.Span.Length),style);break;
            }
        }
        void Blocks(ContainerBlock blocks,string separator,int depth)
        {
            for(int i=0;i<blocks.Count;i++)
            {
                if(i>0)Add(separator);
                var block=blocks[i];
                int blockStart=offset;
                if(block is ListBlock list)
                {
                    int.TryParse(list.OrderedStart,out int start);
                    for(int j=0;j<list.Count;j++)
                    {
                        if(j>0)Add("\n");
                        Add(new string(' ',depth*2)+(list.IsOrdered?$"{start+j}. ":"• "));
                        if(list[j] is ListItemBlock item)Blocks(item,"\n",depth+1);
                    }
                }
                else if(block is CodeBlock code)Add(code.Lines.ToString(),Style.Code);
                else if(block is LeafBlock {Inline:{} content})InlineText(content,block is HeadingBlock?Style.Heading|Style.Strong:Style.Normal);
                else if(block is ContainerBlock nested)Blocks(nested,"\n\n",depth);
                else if(block is not LinkReferenceDefinition)Add(source.Substring(block.Span.Start,block.Span.Length));
                if(blocks is MarkdownDocument && offset>blockStart)this.blocks.Add((block,blockStart,offset));
            }
        }
        Blocks(Markdown.Parse(source,Pipeline),"\n\n",0);
        Plain=string.Concat(parts.Select(p=>p.Text));
    }

    internal readonly record struct Fold(int HeadEnd,int TailStart,int TailEnd);

    // Prefer whole Markdown blocks so the list of alternatives stays attached to its question.
    public Fold Collapsed(string kind,string? question)
    {
        var full=new Fold(Plain.Length,Plain.Length,Plain.Length);
        int cut=Math.Min(360,Plain.Length),lines=1;
        for(int i=0;i<cut;i++)
            if(Plain[i]=='\n' && ++lines>4){cut=i;break;}
        if(cut==Plain.Length || kind=="직접 답변")return full;
        if(cut>0 && char.IsHighSurrogate(Plain[cut-1]))cut--;
        cut=Plain.AsSpan(0,cut).TrimEnd().Length;
        var prefix=new Fold(cut,Plain.Length,Plain.Length);
        if(blocks.Count==0 || kind is not ("미해결 보고" or "최종 보고" or "작업 보고"))return prefix;

        string BlockText(int i)=>Plain[blocks[i].Start..blocks[i].End].Trim();
        string? quoted=string.IsNullOrWhiteSpace(question)?null:Normalize(question);
        bool IsAction((Block Block,int Start,int End) b)
        {
            if(b.Block is not (ParagraphBlock or HeadingBlock or ListBlock))return false;
            string text=Plain[b.Start..b.End].Trim();
            return (quoted!=null && Normalize(text).Contains(quoted,StringComparison.Ordinal)) ||
                text.EndsWith('?') || text.EndsWith('？') || ActionLabel.IsMatch(text) || Recommendation.IsMatch(text);
        }
        int action=blocks.FindIndex(IsAction);
        bool explicitAction=action>=0;
        int tailEnd=Plain.Length;
        if(!explicitAction)
        {
            // Older reports have no decision metadata. Retain an unlabelled closing paragraph too.
            action=blocks.Count-1;
            if(blocks[action].Block is not (ParagraphBlock or ListBlock))return prefix;
        }
        else
        {
            // A labelled appendix after the choices can be folded as well.
            int last=blocks.FindLastIndex(IsAction);
            for(int i=last+1;i<blocks.Count;i++)
                if(EvidenceLabel.IsMatch(BlockText(i))){tailEnd=blocks[i-1].End;break;}
        }
        bool HasEvidenceLabelBefore(int index)
        {
            for(int i=index-1;i>=0;i--)
            {
                string text=BlockText(i);
                if(EvidenceLabel.IsMatch(text))return true;
                if(blocks[i].Block is HeadingBlock || ActionLabel.IsMatch(text))return false;
            }
            return false;
        }
        if(!explicitAction && blocks[action].Block is ListBlock && HasEvidenceLabelBefore(action))return prefix;
        if(explicitAction && blocks[action].Block is ParagraphBlock && !ActionLabel.IsMatch(BlockText(action)))
        {
            // Alternatives written as consecutive prose paragraphs can precede a closing question.
            while(action>0 && blocks[action-1].Block is ParagraphBlock && OptionLabel.IsMatch(BlockText(action-1)))action--;
        }
        if(action>0 && blocks[action-1].Block is ListBlock && !ActionLabel.IsMatch(BlockText(action)) && !HasEvidenceLabelBefore(action-1))action--;
        if(action>0 && blocks[action].Block is ListBlock && blocks[action-1].Block is ParagraphBlock or HeadingBlock)
            action--;
        int intro=0;
        while(intro+1<blocks.Count && blocks[intro].Block is HeadingBlock)intro++;
        var continuous=new Fold(tailEnd,Plain.Length,Plain.Length);
        if(action<=intro)return explicitAction || blocks.Count>1?continuous:prefix;
        int head=blocks[intro].End;
        int tail=blocks[action].Start;
        return Plain.AsSpan(head,tail-head).Trim().IsEmpty?continuous:new(head,tail,tailEnd);
    }

    private static string Normalize(string text)=>Regex.Replace(text,@"\s+"," ").Trim();
    private static readonly Regex ActionLabel=new(@"^(?:다음\s*(?:단계|조치|작업)|권장\s*(?:사항|조치|방안)|추천(?:안|\s*사항)?|제안|선택지|선택\s*사항|(?:진행|수정|해결)\s*방안|next steps?|recommendations?|propos(?:al|ed next steps)|options)\b",RegexOptions.IgnoreCase);
    private static readonly Regex Recommendation=new(@"(?:권장합니다|추천합니다|제안합니다|좋겠습니다)[.!。]?\s*$");
    private static readonly Regex OptionLabel=new(@"^(?:(?:선택지?|옵션|대안|option)\s*[\dA-Z가-다]+|[A-Z\d]+\s*안|첫\s*번째|두\s*번째|첫째|둘째)(?:\s|[:：.)(]|으로|은|는|$)",RegexOptions.IgnoreCase);
    private static readonly Regex EvidenceLabel=new(@"^(?:(?:확인된|확인한)\s*)?(?:원인|근거|진단|검증\s*결과|테스트\s*결과|상세\s*내용|실행\s*기록|로그|root cause|diagnostics?|evidence|test results?|logs?)\s*(?:$|[:：\n(])",RegexOptions.IgnoreCase);

    public void Render(TextBlock target,int length)
    {
        target.Inlines.Clear();
        Append(target,0,length);
    }

    public void Render(TextBlock target,Fold fold)
    {
        target.Inlines.Clear();
        Append(target,0,fold.HeadEnd);
        if(fold.HeadEnd>=fold.TailStart)return;
        target.Inlines.Add(new Run{Text=fold.TailStart==Plain.Length?"…":"\n\n"});
        Append(target,fold.TailStart,fold.TailEnd);
    }

    private void Append(TextBlock target,int start,int end)
    {
        int offset=0;
        foreach(var (text,style) in parts)
        {
            if(offset>=end)break;
            int from=Math.Max(0,start-offset),to=Math.Min(text.Length,end-offset);
            offset+=text.Length;
            if(from>=to)continue;
            var run=new Run{Text=text[from..to]};
            if(style.HasFlag(Style.Strong))run.FontWeight=FontWeights.Bold;
            if(style.HasFlag(Style.Italic))run.FontStyle=Windows.UI.Text.FontStyle.Italic;
            if(style.HasFlag(Style.Code))run.FontFamily=Mono;
            if(style.HasFlag(Style.Heading))run.FontSize=target.FontSize+1;
            target.Inlines.Add(run);
        }
    }
}
