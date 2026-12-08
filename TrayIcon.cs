using System.Drawing;
using System.Runtime.InteropServices;
using LocalWorkbench.Core;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Microsoft.UI.Windowing;
using Forms = System.Windows.Forms;
using WinRT.Interop;

namespace LocalWorkbench;

internal sealed class TrayIcon : Forms.NativeWindow, IDisposable
{
    internal static readonly uint RestoreMessage=RegisterWindowMessage("LocalWorkbench.Restore.v1");
    private static readonly uint taskbarButtonCreated=RegisterWindowMessage("TaskbarButtonCreated");
    private readonly MainWindow window;
    private readonly AppWindow appWindow;
    private readonly Icon? applicationIcon;
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.NotifyIcon icon;
    private AppNotificationManager? notifications;
    private (string Chat,string Report)? balloonTarget;
    internal static string AlertTag(string chat,string report)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(chat+"/"+report)))[..16];

    public TrayIcon(MainWindow window)
    {
        this.window=window;
        appWindow=window.AppWindow;
        menu.Items.Add("열기",null,(_,_)=>Restore());
        menu.Items.Add("완전 종료",null,(_,_)=>window.ExitFromTray());
        applicationIcon=Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        icon=new Forms.NotifyIcon {
            Text=App.DisplayName, Icon=applicationIcon??SystemIcons.Application,
            ContextMenuStrip=menu, Visible=true
        };
        icon.MouseClick+=(_,e)=>{if(e.Button==Forms.MouseButtons.Left)Restore();};
        AssignHandle(WindowNative.GetWindowHandle(window));
        appWindow.Closing+=OnClosing;
        window.BackgroundResult+=ShowResult;
        window.PmAttentionNeeded+=ShowAttention;
        window.PmBadgeChanged+=RefreshBadge;
        RefreshBadge();
        window.ResultRead+=DismissResult;
        icon.BalloonTipClicked+=(_,_)=>{if(balloonTarget is {} target)OpenResult(target.Chat,target.Report);};
        RegisterNotifications();
    }

    private void RegisterNotifications()
    {
        try
        {
            if(!AppNotificationManager.IsSupported())return;
            var manager=AppNotificationManager.Default;
            manager.NotificationInvoked+=NotificationInvoked;
            try {manager.Register(App.DisplayName,new Uri(Path.Combine(AppContext.BaseDirectory,"Assets","Orche.png")));}
            catch {manager.NotificationInvoked-=NotificationInvoked;throw;}
            notifications=manager;
            if(AppInstance.GetCurrent().GetActivatedEventArgs().Data is AppNotificationActivatedEventArgs args)
                NotificationInvoked(manager,args);
        }
        catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
    }
    private void NotificationInvoked(AppNotificationManager sender,AppNotificationActivatedEventArgs args)
    {
        if(args.Arguments.TryGetValue("chat",out var chatId))
        {
            args.Arguments.TryGetValue("report",out var report);
            window.DispatcherQueue.TryEnqueue(()=>OpenResult(chatId,report));
        }
    }
    private void OpenResult(string chatId,string? report)
    {
        if(window.ExitRequested)return;
        Restore();
        window.OpenResult(chatId,report);
    }
    private void ShowResult(Conversation chat)
    {
        var report=new ReportText(chat.Messages[^1].Text);
        var (title,body)=ResultNotification.Format(chat,report.Plain,report.PreviewText);
        ShowAlert(chat,chat.Messages[^1].NavigationKey,title,body);
    }
    private void ShowAttention(Conversation pm,ChatLine report)=>ShowAlert(pm,report.NavigationKey,report.PmSourceTitle+" · 확인 필요",report.Text[(report.PmSourceTitle!.Length+3)..]);
    private (bool Unread,int Mentions)? shownAttention;
    private void RefreshBadge()
    {
        var state=window.TaskbarAttention();
        if(shownAttention==state)return;
        appWindow.Title=App.DisplayName+(state.Unread && state.Mentions==0?" *":"");
        if(shownAttention?.Mentions!=state.Mentions)TaskbarBadge.Set(Handle,state.Mentions);
        shownAttention=state;
    }
    private void ShowAlert(Conversation chat,string report,string title,string body)
    {
        try
        {
            if(notifications!=null)
            {
                var alert=new AppNotificationBuilder().AddArgument("chat",chat.Id).AddArgument("report",report)
                    .AddText(title).AddText(body).BuildNotification();
                alert.Tag=AlertTag(chat.Id,report);
                notifications.Show(alert);
                return;
            }
        }
        catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
        balloonTarget=(chat.Id,report);
        try {icon.ShowBalloonTip(5000,title,body,Forms.ToolTipIcon.None);}
        catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
    }
    private async void DismissResult(string tag)
    {
        if(notifications==null)return;
        try {await notifications.RemoveByTagAsync(tag);}
        catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
    }

    protected override void WndProc(ref Forms.Message message)
    {
        if(message.Msg==RestoreMessage){Restore();return;}
        base.WndProc(ref message);
        if(message.Msg==taskbarButtonCreated){shownAttention=null;RefreshBadge();}
    }
    private void Restore()
    {
        if(window.ExitRequested)return;
        appWindow.Show();
        App.ShowExistingWindow(Handle);
    }
    private void OnClosing(AppWindow sender,AppWindowClosingEventArgs args)
    {
        if(window.CanClose)return;
        args.Cancel=true;
        sender.Hide();
    }
    public void Dispose()
    {
        appWindow.Closing-=OnClosing;
        window.BackgroundResult-=ShowResult;
        window.PmAttentionNeeded-=ShowAttention;
        window.PmBadgeChanged-=RefreshBadge;
        window.ResultRead-=DismissResult;
        if(notifications!=null)
        {
            notifications.NotificationInvoked-=NotificationInvoked;
            notifications.Unregister();
        }
        ReleaseHandle();
        icon.Visible=false;
        icon.Dispose();
        menu.Dispose();
        applicationIcon?.Dispose();
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
}
