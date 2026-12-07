using Markdig;
using Markdig.Helpers;
using Markdig.Extensions.Tables;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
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
    private sealed record Snippet(string Language,string Source);
    private sealed record Cell(Block Group,int Row,int Column,Cell? Parent,string? Marker=null);
    private sealed record Part(string Text,Style Style,Snippet? Code=null,Uri? Target=null,Cell? Cell=null,bool LayoutOnly=false,bool Rule=false);
    private readonly List<Part> parts=[];
    private readonly Dictionary<Table,int[]> tableWidths=[];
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

    public static string ToPlainSummary(string? markdown)=>string.IsNullOrWhiteSpace(markdown)?"":
        LocalWorkbench.Core.MessageIndexSummary.CleanPlainText(Markdown.ToPlainText(markdown,Pipeline));

    private static MarkdownPipeline BuildPipeline()
    {
        var builder=new MarkdownPipelineBuilder().UsePipeTables();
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

    public ReportText(string source,string? project=null)
    {
        Cell? cell=null;
        int offset=0;
        Uri? target=null;
        Uri? Resolve(string value)
        {
            if(Uri.TryCreate(value,UriKind.Absolute,out var absolute))
                return absolute.IsFile || absolute.Scheme is "https" or "http"?absolute:null;
            if(project==null || value.StartsWith('#') || !Uri.TryCreate(new Uri(Path.TrimEndingDirectorySeparator(project)+Path.DirectorySeparatorChar),value,out var relative))return null;
            return relative.IsFile?relative:null;
        }
        void Add(string text,Style style=Style.Normal)
        {
            if(text.Length!=0){parts.Add(new(text,style,Target:target,Cell:cell));offset+=text.Length;}
        }
        void InlineText(Inline inline,Style style)
        {
            switch(inline)
            {
                case LiteralInline literal: Add(literal.Content.ToString(),style);break;
                case CodeInline code when target==null && Regex.IsMatch(code.Content,@"^(?:[A-Za-z]:[\\/])?(?:[\w.~-]+[\\/])+(?:[\w.~-]+\.[\w-]+)?$"):
                    target=Resolve(code.Content);
                    Add(target?.IsFile==true?Path.GetFileName(Path.TrimEndingDirectorySeparator(target.LocalPath))+
                        (Path.EndsInDirectorySeparator(target.LocalPath)?"/":""):code.Content,style|Style.Code);
                    target=null;break;
                case CodeInline code: Add(code.Content,style|Style.Code);break;
                case LineBreakInline: Add("\n");break;
                case HtmlEntityInline entity: Add(entity.Transcoded.ToString(),style);break;
                case AutolinkInline link:
                    target=link.IsEmail?null:Resolve(link.Url);Add(target?.IsFile==true?Path.GetFileName(target.LocalPath):link.Url,style);target=null;break;
                case LinkInline {IsImage:false,Url:{Length:>0} url} link:
                    target=Resolve(url);
                    if(target?.IsFile==true && (link.IsAutoLink || link.FirstChild is LiteralInline label && label.Content.ToString()==url))
                        Add(Path.GetFileName(Path.TrimEndingDirectorySeparator(target.LocalPath)),style);
                    else foreach(var child in link)InlineText(child,style);
                    target=null;break;
                case ContainerInline container:
                    if(container is EmphasisInline emphasis)
                    {
                        if(emphasis.DelimiterCount>=2)style|=Style.Strong;
                        if(emphasis.DelimiterCount%2!=0)style|=Style.Italic;
                    }
                    foreach(var child in container)InlineText(child,style);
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
                    var parent=cell;
                    for(int j=0;j<list.Count;j++)
                    {
                        var marker=list.IsOrdered?$"{start+j}.":"•";
                        cell=new(list,j,1,parent,marker);
                        string prefix=(j==0?"":"\n")+new string(' ',depth*2)+marker+" ";
                        parts.Add(new(prefix,Style.Normal,Cell:cell,LayoutOnly:true));
                        offset+=prefix.Length;
                        if(list[j] is ListItemBlock item)Blocks(item,"\n",depth+1);
                    }
                    cell=parent;
                }
                else if(block is Table table)
                {
                    var parent=cell;
                    var widths=new int[table.Max(row=>((TableRow)row).Count)];
                    tableWidths.Add(table,widths);
                    for(int row=0;row<table.Count;row++)
                    {
                        var cells=(TableRow)table[row];
                        for(int col=0;col<cells.Count;col++)
                        {
                            cell=new(table,row,col,parent);
                            parts.Add(new(col==0?"\n":"\t",Style.Normal,Cell:cell,LayoutOnly:true));
                            offset++;
                            int before=offset;
                            Blocks((TableCell)cells[col],"\n",depth);
                            widths[col]=Math.Max(widths[col],Math.Clamp(offset-before,10,46));
                        }
                    }
                    cell=parent;
                }
                else if(block is ThematicBreakBlock)
                {
                    parts.Add(new("—",Style.Normal,Cell:cell,Rule:true));
                    offset++;
                }
                else if(block is CodeBlock code)
                {
                    var body=code.Lines.ToString();
                    var ending=code.Lines.Count==0?"":code.Lines.Lines[code.Lines.Count-1].NewLine.AsString();
                    var snippet=new Snippet((code as FencedCodeBlock)?.Info??"",body+ending);
                    // Reserve a display position for an empty fenced block as well.
                    string display=body.Length==0?"\n":body;
                    parts.Add(new(display,Style.Code,snippet,Cell:cell));
                    offset+=display.Length;
                }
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
        if(kind is "직접 답변" or "진행 중 답변" or "최종 보고" or "미해결 보고")
        {
            // Only collapse identifiable supporting material; keep surrounding prose intact.
            for(int i=0;i<blocks.Count;i++)
            {
                var detail=blocks[i];
                bool labeled=EvidenceLabel.IsMatch(Plain[detail.Start..detail.End].Trim()) &&
                    (detail.Block is HeadingBlock || detail.End-detail.Start<80);
                if(labeled && i+1<blocks.Count && blocks[i+1].Block is not HeadingBlock)detail=blocks[i+1];
                else if(detail.Block is not CodeBlock)continue;
                var text=Plain[detail.Start..detail.End].Trim();
                if(text.Length<900 && text.Count(c=>c=='\n')<11)continue;
                if(detail.Block is not CodeBlock && (text.Contains('?') || text.Contains('？') ||
                    ActionLabel.IsMatch(text) || Recommendation.IsMatch(text) ||
                    (!string.IsNullOrWhiteSpace(question) && Normalize(text).Contains(Normalize(question),StringComparison.Ordinal))))continue;
                if(Plain[..detail.Start].Trim().Length==0 && Plain[detail.End..].Trim().Length==0)continue;
                return new(detail.Start,detail.End,Plain.Length);
            }
            return full;
        }
        int cut=Math.Min(360,Plain.Length),lines=1;
        for(int i=0;i<cut;i++)
            if(Plain[i]=='\n' && ++lines>4){cut=i;break;}
        if(cut==Plain.Length)return full;
        if(cut>0 && char.IsHighSurrogate(Plain[cut-1]))cut--;
        cut=Plain.AsSpan(0,cut).TrimEnd().Length;
        var prefix=new Fold(cut,Plain.Length,Plain.Length);
        if(blocks.Count==0 || kind!="작업 보고")return prefix;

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

    public List<TextBlock> Render(StackPanel target,Fold fold,double fontSize,Func<string,string,string,Microsoft.UI.Xaml.FrameworkElement> codeView,Action<Uri> open)
    {
        target.Children.Clear();
        var textBlocks=new List<TextBlock>();
        var groups=new Dictionary<Block,Grid>();
        var hosts=new Dictionary<Cell,StackPanel>();
        StackPanel Host(Cell? cell)
        {
            if(cell==null)return target;
            if(hosts.TryGetValue(cell,out var existing))return existing;
            var table=cell.Group as Table;
            if(!groups.TryGetValue(cell.Group,out var grid))
            {
                grid=new Grid();
                groups.Add(cell.Group,grid);
                var parent=Host(cell.Parent);
                if(table==null)
                {
                    parent.Children.Add(grid);
                    grid.RowSpacing=5;grid.ColumnSpacing=7;
                    grid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                    grid.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
                }
                else
                {
                    foreach(var width in tableWidths[table])
                        grid.ColumnDefinitions.Add(new(){Width=new(Math.Max(1,width),GridUnitType.Star)});
                    var scroller=new ScrollViewer{HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
                        HorizontalScrollMode=ScrollMode.Enabled,VerticalScrollMode=ScrollMode.Disabled,
                        VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,Content=grid};
                    double minimum=tableWidths[table].Length*72;
                    grid.Width=minimum;
                    scroller.SizeChanged+=(_,e)=>grid.Width=Math.Max(minimum,e.NewSize.Width);
                    parent.Children.Add(scroller);
                }
            }
            while(grid.RowDefinitions.Count<=cell.Row)grid.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var host=new StackPanel{Spacing=4};
            hosts.Add(cell,host);
            FrameworkElement content=host;
            if(table!=null)
            {
                bool header=((TableRow)table[cell.Row]).IsHeader;
                var border=new Border{Child=host,Padding=new Thickness(8,5,8,5),BorderThickness=new Thickness(0,0,0,1),
                    BorderBrush=(Brush)Application.Current.Resources["StudioLine"]};
                if(header)border.Background=(Brush)Application.Current.Resources["StudioRaised"];
                content=border;
            }
            else
            {
                var marker=new TextBlock{Text=cell.Marker,FontSize=fontSize,HorizontalAlignment=HorizontalAlignment.Right};
                Grid.SetRow(marker,cell.Row);grid.Children.Add(marker);
            }
            Grid.SetRow(content,cell.Row);Grid.SetColumn(content,cell.Column);grid.Children.Add(content);
            return host;
        }
        Cell? activeCell=null;
        StackPanel container=target;
        TextBlock? prose=null;
        string breaks="";
        void Prose(string text,Style style,Uri? destination=null)
        {
            if(text is "\n" or "\n\n"){if(prose!=null)breaks+=text;return;}
            if(prose==null)
            {
                prose=new TextBlock{FontSize=fontSize,IsTextSelectionEnabled=true,TextWrapping=Microsoft.UI.Xaml.TextWrapping.Wrap};
                if(activeCell?.Group is Table table)
                {
                    if(((TableRow)table[activeCell.Row]).IsHeader)prose.FontWeight=FontWeights.SemiBold;
                    if(activeCell.Column<table.ColumnDefinitions.Count)
                        prose.TextAlignment=table.ColumnDefinitions[activeCell.Column].Alignment switch {
                            TableColumnAlign.Right=>TextAlignment.Right,TableColumnAlign.Center=>TextAlignment.Center,_=>TextAlignment.Left};
                }
                container.Children.Add(prose);textBlocks.Add(prose);
            }
            if(breaks.Length>0){prose.Inlines.Add(new Run{Text=breaks});breaks="";}
            var run=new Run{Text=text};
            if(style.HasFlag(Style.Strong))run.FontWeight=FontWeights.Bold;
            if(style.HasFlag(Style.Italic))run.FontStyle=Windows.UI.Text.FontStyle.Italic;
            if(style.HasFlag(Style.Code))run.FontFamily=Mono;
            if(style.HasFlag(Style.Heading))run.FontSize=fontSize+1;
            if(destination==null)prose.Inlines.Add(run);
            else
            {
                var link=new Microsoft.UI.Xaml.Documents.Hyperlink();
                link.Inlines.Add(run);
                ToolTipService.SetToolTip(link,destination.IsFile?destination.LocalPath+destination.Fragment:destination.AbsoluteUri);
                link.Click+=(_,_)=>open(destination);
                prose.Inlines.Add(link);
            }
        }
        void Range(int start,int end)
        {
            int offset=0;
            foreach(var part in parts)
            {
                if(offset>=end)break;
                int from=Math.Max(0,start-offset),to=Math.Min(part.Text.Length,end-offset);
                offset+=part.Text.Length;
                if(from>=to)continue;
                if(activeCell!=part.Cell)
                {
                    activeCell=part.Cell;container=Host(activeCell);prose=null;breaks="";
                }
                if(part.LayoutOnly)continue;
                if(part.Rule)
                {
                    var rule=new Border{Height=1,Background=(Brush)Application.Current.Resources["StudioLine"],Margin=new Thickness(0,3,0,3)};
                    AutomationProperties.SetName(rule,"구분선");
                    container.Children.Add(rule);prose=null;breaks="";continue;
                }
                var visible=part.Text[from..to];
                if(part.Code is not {} snippet){Prose(visible,part.Style,part.Target);continue;}
                var display=(from>0?"…":"")+visible+(to<part.Text.Length?"…":"");
                container.Children.Add(codeView(snippet.Language,display,snippet.Source));
                prose=null;
                breaks="";
            }
        }
        Range(0,fold.HeadEnd);
        if(fold.HeadEnd>=fold.TailStart)return textBlocks;
        if(fold.TailStart<Plain.Length)Prose("\n\n",Style.Normal);
        else if(prose!=null)Prose("…",Style.Normal);
        Range(fold.TailStart,fold.TailEnd);
        return textBlocks;
    }
}
