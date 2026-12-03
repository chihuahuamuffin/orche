using Markdig;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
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
        void Add(string text,Style style=Style.Normal)
        {
            if(text.Length!=0)parts.Add((text,style));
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
            }
        }
        Blocks(Markdown.Parse(source,Pipeline),"\n\n",0);
        Plain=string.Concat(parts.Select(p=>p.Text));
    }

    public void Render(TextBlock target,int length,bool ellipsis=false)
    {
        target.Inlines.Clear();
        foreach(var (text,style) in parts)
        {
            if(length<=0)break;
            int count=Math.Min(length,text.Length);
            var run=new Run{Text=text[..count]};
            if(style.HasFlag(Style.Strong))run.FontWeight=FontWeights.Bold;
            if(style.HasFlag(Style.Italic))run.FontStyle=Windows.UI.Text.FontStyle.Italic;
            if(style.HasFlag(Style.Code))run.FontFamily=Mono;
            if(style.HasFlag(Style.Heading))run.FontSize=target.FontSize+1;
            target.Inlines.Add(run);
            length-=count;
        }
        if(ellipsis)target.Inlines.Add(new Run{Text="…"});
    }
}
