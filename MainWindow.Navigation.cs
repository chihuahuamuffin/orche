using System.Collections.ObjectModel;
using LocalWorkbench.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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

public sealed class MessageIndexMark(ChatLine message,int number)
{
    public ChatLine Message=>message;
    public string Label { get; }=number+". "+Preview(message);
    private static string Preview(ChatLine line)
    {
        var text=line.Text.Trim();
        if(text.Length==0)text=line.Files?.FirstOrDefault()?.Name??"메시지";
        int end=text.IndexOfAny(['\r','\n']);
        int take=Math.Min(64,end<0?text.Length:end);
        return take<text.Length?text[..take]+"…":text;
    }
    public override string ToString()=>Label;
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

    private void SyncMessageIndex()
    {
        syncingIndex=true;
        try
        {
            int common=0;
            while(common<Math.Min(indexMarks.Count,messageAnchors.Count) &&
                ReferenceEquals(indexMarks[common].Message,messageAnchors[common].Message))common++;
            if(common==0 && indexMarks.Count>0)indexMarks.Clear();
            while(indexMarks.Count>common)indexMarks.RemoveAt(indexMarks.Count-1);
            for(int i=common;i<messageAnchors.Count;i++)indexMarks.Add(new(messageAnchors[i].Message,i+1));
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
        if(!syncingIndex && MessageIndex.SelectedItem is MessageIndexMark mark)JumpToMark(mark);
    }
    private void ClickIndex(object sender,ItemClickEventArgs e)
    {
        if(e.ClickedItem is MessageIndexMark mark)JumpToMark(mark);
    }
}
