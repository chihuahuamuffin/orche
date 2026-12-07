using System.Collections.ObjectModel;
using LocalWorkbench.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace LocalWorkbench;

public sealed class SidebarResizeHandle : Control
{
    public SidebarResizeHandle()=>ProtectedCursor=InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    protected override AutomationPeer OnCreateAutomationPeer()=>new GripPeer(this);
    private sealed class GripPeer(SidebarResizeHandle owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore()=>AutomationControlType.Thumb;
        protected override string GetClassNameCore()=>nameof(SidebarResizeHandle);
    }
    protected override void OnPointerEntered(PointerRoutedEventArgs e)
    {
        base.OnPointerEntered(e);VisualStateManager.GoToState(this,"PointerOver",false);
    }
    protected override void OnPointerExited(PointerRoutedEventArgs e)
    {
        base.OnPointerExited(e);VisualStateManager.GoToState(this,"Normal",false);
    }
}

public sealed class MessageIndexMark(ChatLine message,int number) : INotifyPropertyChanged
{
    public ChatLine Message=>message;
    public int Number=>number;
    public string AccessibleLabel { get; private set; }="";
    public int HoverDistance { get; private set; }=4;
    public bool IsHoverTarget=>HoverDistance==0;
    public bool IsSelectedMark { get; private set; }
    public Visibility SelectedVisibility=>IsSelectedMark?Visibility.Visible:Visibility.Collapsed;
    public double TickWidth=>IsSelectedMark?15:HoverDistance switch {0=>20,1=>15,2=>11,3=>9,_=>7};
    public double TickHeight=>IsSelectedMark?3:2;
    public double TickOpacity=>HoverDistance switch {0=>1,1=>.78,2=>.65,3=>.55,_=>.45};
    public event PropertyChangedEventHandler? PropertyChanged;
    public void SetLabel(string label)
    {
        if(label==AccessibleLabel)return;
        AccessibleLabel=label;
        PropertyChanged?.Invoke(this,new(nameof(AccessibleLabel)));
    }
    public void SetState(int distance,bool selected)
    {
        distance=Math.Min(4,distance);
        if(distance==HoverDistance && selected==IsSelectedMark)return;
        HoverDistance=distance;
        IsSelectedMark=selected;
        PropertyChanged?.Invoke(this,new(string.Empty));
    }
    public override string ToString()=>AccessibleLabel;
}

public sealed partial class MainWindow
{
    private double? preferredSidebarWidth;
    private uint? gripPointer;
    private double gripStartX,gripStartWidth;
    private double ConstrainSidebar(double desired,double width)
        =>Math.Clamp(desired,150,Math.Clamp(width-(detailsOpen && width>=1020?700:330),150,520));

    private void GripPressed(object sender,PointerRoutedEventArgs e)
    {
        var point=e.GetCurrentPoint(WorkspaceGrid);
        if(gripPointer!=null || !point.Properties.IsLeftButtonPressed || !SidebarGrip.CapturePointer(e.Pointer))return;
        gripPointer=e.Pointer.PointerId;gripStartX=point.Position.X;gripStartWidth=LeftCol.ActualWidth;
        SidebarGrip.Focus(FocusState.Pointer);e.Handled=true;
    }
    private void GripMoved(object sender,PointerRoutedEventArgs e)
    {
        if(e.Pointer.PointerId!=gripPointer)return;
        double desired=gripStartWidth+e.GetCurrentPoint(WorkspaceGrid).Position.X-gripStartX;
        preferredSidebarWidth=ConstrainSidebar(desired,WorkspaceGrid.ActualWidth);
        LayoutPanels();e.Handled=true;
    }
    private void GripReleased(object sender,PointerRoutedEventArgs e)
    {
        if(e.Pointer.PointerId!=gripPointer)return;
        FinishResize();SidebarGrip.ReleasePointerCapture(e.Pointer);e.Handled=true;
    }
    private void GripCaptureLost(object sender,PointerRoutedEventArgs e)
    {
        if(e.Pointer.PointerId==gripPointer)FinishResize();
    }
    private void FinishResize()
    {
        gripPointer=null;
        if(!closing && preferredSidebarWidth is double width && width!=gripStartWidth)store.SaveSidebarWidth(width);
    }
    private void GripKeyDown(object sender,KeyRoutedEventArgs e)
    {
        if(e.Key is not (VirtualKey.Left or VirtualKey.Right))return;
        preferredSidebarWidth=ConstrainSidebar(LeftCol.ActualWidth+(e.Key==VirtualKey.Right?16:-16),WorkspaceGrid.ActualWidth);
        LayoutPanels();store.SaveSidebarWidth(preferredSidebarWidth.Value);e.Handled=true;
    }

    private readonly List<(ChatLine Message,FrameworkElement View)> messageAnchors=new();
    private readonly ObservableCollection<MessageIndexMark> indexMarks=new();
    private bool syncingIndex;
    private ChatLine? jumpTarget;
    private double jumpOffset;

    private Point? lastIndexPointer;
    private bool indexHoverQueued;
    private int hoverIndex=-1;
    private ScrollViewer? indexScroll;
    private MessageIndexPreview Summary(MessageIndexMark mark)=>MessageIndexSummary.Build(
        current!.Messages,mark.Message,ReportText.ToPlainSummary,CurrentRun!=null,CurrentRun?.Preview,CurrentRun?.Thought);

    private void UpdateWave(int center)
    {
        if(center<0)return;
        for(int i=Math.Max(0,center-3);i<=Math.Min(indexMarks.Count-1,center+3);i++)
            indexMarks[i].SetState(hoverIndex<0?4:Math.Abs(i-hoverIndex),i==MessageIndex.SelectedIndex);
    }
    private void SetHover(int index)
    {
        if(index==hoverIndex)return;
        int previous=hoverIndex;
        hoverIndex=index;
        UpdateWave(previous);
        UpdateWave(index);
    }
    private void HideIndexCard()
    {
        lastIndexPointer=null;
        ClearIndexHover();
    }
    private void ClearIndexHover()
    {
        SetHover(-1);
        MessageIndexPreviewCard.Visibility=Visibility.Collapsed;
    }
    private static ScrollViewer? FindIndexScroll(DependencyObject root)
    {
        if(root is ScrollViewer scroll)return scroll;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            if(FindIndexScroll(VisualTreeHelper.GetChild(root,i)) is {} found)return found;
        return null;
    }
    private void IndexLoaded(object sender,RoutedEventArgs e)
    {
        MessageIndex.SizeChanged-=IndexHostResized;
        MessageIndex.SizeChanged+=IndexHostResized;
        if(indexScroll!=null)indexScroll.ViewChanged-=IndexScrolled;
        indexScroll=FindIndexScroll(MessageIndex);
        if(indexScroll!=null)indexScroll.ViewChanged+=IndexScrolled;
    }
    private void IndexScrolled(object? sender,ScrollViewerViewChangedEventArgs e)
    {
        UpdateIndexHover();
    }
    private void IndexHostResized(object sender,SizeChangedEventArgs e)=>RefreshIndexAfterLayout();
    private void RefreshIndexAfterLayout()
    {
        if(lastIndexPointer==null || closing)return;
        UpdateIndexHover();
        if(!indexHoverQueued)
            indexHoverQueued=DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>{
                indexHoverQueued=false;
                if(!closing)UpdateIndexHover();
            });
    }
    private void IndexExited(object sender,PointerRoutedEventArgs e)=>HideIndexCard();
    private void IndexMoved(object sender,PointerRoutedEventArgs e)
    {
        lastIndexPointer=e.GetCurrentPoint(ConversationArea).Position;
        UpdateIndexHover();
    }
    private void UpdateIndexHover()
    {
        if(lastIndexPointer is not {} point)return;
        if(current==null || indexMarks.Count==0){HideIndexCard();return;}
        Rect Bounds(FrameworkElement element)=>element.TransformToVisual(ConversationArea)
            .TransformBounds(new Rect(0,0,element.ActualWidth,element.ActualHeight));
        if(Bounds(MessageIndex).Contains(point) && MessageIndex.ItemsPanelRoot is {} panel)
        {
            foreach(var item in panel.Children.OfType<ListViewItem>())
            {
                var bounds=Bounds(item);
                if(!bounds.Contains(point) || point.Y>=bounds.Bottom)continue;
                int index=MessageIndex.IndexFromContainer(item);
                if(index<0 || index>=indexMarks.Count)continue;
                SetHover(index);
                RefreshMessageIndexHoverCardIfVisible();
                return;
            }
        }
        ClearIndexHover();
    }
    private void RefreshMessageIndexHoverCardIfVisible()
    {
        if(hoverIndex<0)return;
        if(current==null || hoverIndex>=indexMarks.Count ||
            MessageIndex.ContainerFromIndex(hoverIndex) is not ListViewItem item){ClearIndexHover();return;}
        var host=ChatScroll;
        var point=item.TransformToVisual(host).TransformPoint(new Point(item.ActualWidth,item.ActualHeight/2));
        double y=item.TransformToVisual(MessageIndex).TransformPoint(new Point(0,item.ActualHeight/2)).Y;
        double availableHeight=host.ActualHeight-16;
        if(y+item.ActualHeight/2<=0 || y-item.ActualHeight/2>=MessageIndex.ActualHeight){ClearIndexHover();return;}
        if(host.ActualWidth<176 || availableHeight<=0){MessageIndexPreviewCard.Visibility=Visibility.Collapsed;return;}
        var mark=indexMarks[hoverIndex];
        var summary=Summary(mark);
        mark.SetLabel(MessageIndexSummary.BuildAccessibleLabel(mark.Number,summary));
        MessageIndexPreviewQuestion.Text=summary.Question;
        MessageIndexPreviewAnswer.Text=summary.Answer;
        double left=Math.Clamp(point.X+8,0,host.ActualWidth-176);
        double width=Math.Clamp(host.ActualWidth-left-16,160,320);
        var card=MessageIndexPreviewCard;
        card.Visibility=Visibility.Visible;
        card.MinWidth=Math.Min(180,width);
        card.MaxWidth=width;
        card.Margin=new Thickness(0);
        card.Measure(new Size(width,availableHeight));
        double height=card.DesiredSize.Height;
        // A constrained DesiredSize can hide overflow when it reaches the height limit.
        if(height>=availableHeight)
        {
            card.Measure(new Size(width,double.PositiveInfinity));
            height=card.DesiredSize.Height;
            if(height>availableHeight){card.Visibility=Visibility.Collapsed;return;}
        }
        double top=Math.Clamp(point.Y-height/2,8,host.ActualHeight-height-8);
        card.Margin=new Thickness(host.Margin.Left+left,top,0,0);
    }

    private void SyncMessageIndex()
    {
        syncingIndex=true;
        try
        {
            int common=0;
            while(common<Math.Min(indexMarks.Count,messageAnchors.Count) &&
                ReferenceEquals(indexMarks[common].Message,messageAnchors[common].Message))common++;
            if(messageAnchors.Count==0)HideIndexCard();
            else if(hoverIndex>=common)ClearIndexHover();
            if(common==0 && indexMarks.Count>0)indexMarks.Clear();
            while(indexMarks.Count>common)indexMarks.RemoveAt(indexMarks.Count-1);
            for(int i=common;i<messageAnchors.Count;i++)indexMarks.Add(new(messageAnchors[i].Message,i+1));
            foreach(var mark in indexMarks)mark.SetLabel(MessageIndexSummary.BuildAccessibleLabel(mark.Number,Summary(mark)));
            MessageIndex.Visibility=ToVisibility(indexMarks.Count>0);
        }
        finally{syncingIndex=false;}
    }
    private double MessageTop(int index)=>messageAnchors[index].View.TransformToVisual((UIElement)ChatScroll.Content).TransformPoint(new Point()).Y;

    private void UpdateMessageIndex()
    {
        if(syncingIndex || messageAnchors.Count==0 || messageAnchors[0].View.ActualHeight<=0)return;
        double offset=ChatScroll.VerticalOffset;
        // Several short messages near the end can have the same reachable scroll offset.
        if(jumpTarget!=null && MessageIndex.SelectedItem is MessageIndexMark mark && ReferenceEquals(mark.Message,jumpTarget) &&
            Math.Abs(offset-jumpOffset)<=EndTolerance && Math.Abs(offset-ReachableOffset(MessageIndex.SelectedIndex))<=EndTolerance)return;
        jumpTarget=null;
        int first=0,last=messageAnchors.Count-1;
        if(ChatScroll.ScrollableHeight>0 && offset>=ChatScroll.ScrollableHeight-EndTolerance)first=last;
        while(first<last)
        {
            int mid=first+(last-first+1)/2;
            if(MessageTop(mid)<=offset+14)first=mid;
            else last=mid-1;
        }
        if(MessageIndex.SelectedIndex==first)return;
        syncingIndex=true;
        try
        {
            MessageIndex.SelectedIndex=first;
            MessageIndex.ScrollIntoView(indexMarks[first]);
        }
        finally{syncingIndex=false;}
    }
    private double ReachableOffset(int index)=>Math.Clamp(MessageTop(index)-10,0,ChatScroll.ScrollableHeight);
    private void JumpToMark(MessageIndexMark mark)
    {
        int index=indexMarks.IndexOf(mark);
        if(syncingIndex || index<0 || index>=messageAnchors.Count || messageAnchors[index].View.ActualHeight<=0)return;
        jumpTarget=mark.Message;
        jumpOffset=ReachableOffset(index);
        followTranscriptEnd=jumpOffset>=ChatScroll.ScrollableHeight-EndTolerance;
        ChatScroll.ChangeView(null,jumpOffset,null,true);
        UpdateLatestButton();
    }
    private void SelectIndex(object sender,SelectionChangedEventArgs e)
    {
        foreach(var mark in e.RemovedItems.OfType<MessageIndexMark>())mark.SetState(mark.HoverDistance,false);
        foreach(var mark in e.AddedItems.OfType<MessageIndexMark>())mark.SetState(mark.HoverDistance,true);
        if(!syncingIndex && MessageIndex.SelectedItem is MessageIndexMark selected)JumpToMark(selected);
    }
    private void ClickIndex(object sender,ItemClickEventArgs e)
    {
        if(e.ClickedItem is MessageIndexMark mark)JumpToMark(mark);
    }
}
