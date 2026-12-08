using LocalWorkbench.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    private readonly Dictionary<string,FrameworkElement> lineViews=new();
    private string? pendingScrollKey,unreadBoundaryKey;
    private double pendingTop;

    private bool SourceVisible(Conversation child,ChatLine line) =>
        current==child && IsForeground && lineViews.TryGetValue(line.NavigationKey,out var view) &&
        view.IsLoaded && view.ActualHeight>0 && ViewTop(view)<ChatScroll.ViewportHeight && ViewTop(view)+view.ActualHeight>0;

    private void ReadMirroredReports(Conversation child,IEnumerable<ChatLine> seen)
    {
        if(child.Board!=null)
        {
            foreach(var group in seen.Where(m=>m.PmSessionIds is {Length:1} && m.PmSourceMessageKey!=null).GroupBy(m=>m.PmSessionIds![0]))
            {
                var origin=chats.FirstOrDefault(c=>c.Id==group.Key);
                if(origin==null)continue;
                var keys=group.Select(m=>m.PmSourceMessageKey).ToHashSet();
                var originals=origin.Messages.Where(m=>keys.Contains(m.PmSourceMessageKey??m.NavigationKey)).ToArray();
                if(originals.Length==0)continue;
                foreach(var line in originals)
                {
                    line.SourceRead=true;line.PmUnread=false;
                    ResultRead?.Invoke(TrayIcon.AlertTag(origin.Id,line.NavigationKey));
                }
                if(!origin.Messages.Any(m=>m.PmUnread))origin.UnreadResultTag=null;
                store.Save(origin);
            }
            return;
        }
        if(ManagerOf(child) is not {} pm)return;
        var mirrors=pm.ReadReportsFrom(child.Id,seen);
        if(mirrors.Length==0)return;
        foreach(var mirror in mirrors)
            ResultRead?.Invoke(TrayIcon.AlertTag(pm.Id,mirror.NavigationKey));
        store.Save(pm);PmBadgeChanged?.Invoke();DrawList();
    }

    private void MarkSessionRead(object sender,RoutedEventArgs args)
    {
        if(sender is not MenuFlyoutItem {Tag:Conversation chat})return;
        var unread=chat.Messages.Where(m=>m.PmUnread).ToArray();
        var sessionTag=chat.UnreadResultTag;
        ReadMirroredReports(chat,chat.Messages);
        foreach(var line in unread)line.PmUnread=false;
        chat.UnreadResultTag=null;
        store.Save(chat);
        if(chat==current)
        {
            unreadBoundaryKey=null;
            DrawCurrent();
        }
        DrawList();
        PmBadgeChanged?.Invoke();
        foreach(var line in unread)ResultRead?.Invoke(TrayIcon.AlertTag(chat.Id,line.NavigationKey));
        if(sessionTag!=null)ResultRead?.Invoke(sessionTag);
    }

    private double ViewTop(FrameworkElement view)=>view.TransformToVisual(ChatScroll).TransformPoint(new Point()).Y;

    private void BeginTranscriptVisit(Conversation? chat,string? notificationTarget)
    {
        lineViews.Clear();
        if(chat?.UnreadResultTag!=null && !chat.Messages.Any(m=>m.PmUnread) &&
            chat.Messages.LastOrDefault() is {} legacy)legacy.PmUnread=true;
        unreadBoundaryKey=chat?.Messages.FirstOrDefault(m=>m.PmUnread && m.ReportUpdatedAt==null)?.NavigationKey;
        var target=chat?.Messages.FirstOrDefault(m=>m.NavigationKey==notificationTarget) ??
            chat?.Messages.FirstOrDefault(m=>m.PmUnread && chat.MentionsUser(m)) ?? chat?.Messages.FirstOrDefault(m=>m.PmUnread);
        pendingScrollKey=target?.NavigationKey;pendingTop=56;
        followTranscriptEnd=target==null;
    }

    private void PreserveReadingPosition()
    {
        if(followTranscriptEnd || pendingScrollKey!=null || ChatScroll.ActualHeight<=0)return;
        foreach(var (key,view) in lineViews)
        {
            if(view.ActualHeight<=0)continue;
            var top=ViewTop(view);
            if(top+view.ActualHeight<=0)continue;
            pendingScrollKey=key;pendingTop=top;return;
        }
    }

    private bool ApplyReadingPosition()
    {
        if(ChatBody.Visibility!=Visibility.Visible || ChatScroll.ActualHeight<=0)return false;
        ChatScroll.UpdateLayout();
        if(lineViews.TryGetValue(pendingScrollKey!,out var view) && view.ActualHeight>0)
        {
            double offset=Math.Clamp(ChatScroll.VerticalOffset+ViewTop(view)-pendingTop,0,ChatScroll.ScrollableHeight);
            followTranscriptEnd=ChatScroll.ScrollableHeight-offset<=EndTolerance;
            if(Math.Abs(offset-ChatScroll.VerticalOffset)>0.5)ChatScroll.ChangeView(null,offset,null,true);
        }
        pendingScrollKey=null;
        return true;
    }

    private Grid UnreadBoundary()
    {
        var grid=new Grid{ColumnSpacing=10};
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        grid.ColumnDefinitions.Add(new());
        var label=Text("여기부터 새 메시지",12,true);
        label.Foreground=(Brush)Application.Current.Resources["StudioAccent"];
        Grid.SetColumn(label,1);grid.Children.Add(label);
        foreach(int column in new[]{0,2})
        {
            var rule=new Border{Height=1,VerticalAlignment=VerticalAlignment.Center,Opacity=.55,Background=label.Foreground};
            Grid.SetColumn(rule,column);grid.Children.Add(rule);
        }
        return grid;
    }

    private ChatLine? NextUnreadOutsideView()
    {
        return current?.Messages.FirstOrDefault(m=>m.PmUnread && lineViews.TryGetValue(m.NavigationKey,out var view) &&
            view.ActualHeight>0 && (ViewTop(view)+view.ActualHeight<=0 || ViewTop(view)>=ChatScroll.ActualHeight));
    }

    private void GoToUnread(object sender,RoutedEventArgs args)
    {
        if(NextUnreadOutsideView() is not {} next)return;
        pendingScrollKey=next.NavigationKey;pendingTop=56;
        QueueTranscriptScroll();
    }
}
