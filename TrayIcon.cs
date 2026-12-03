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
    private readonly MainWindow window;
    private readonly AppWindow appWindow;
    private readonly Icon? applicationIcon;
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.NotifyIcon icon;
    private AppNotificationManager? notifications;
    private string? balloonChatId;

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
        window.ResultRead+=DismissResult;
        icon.BalloonTipClicked+=(_,_)=>{if(balloonChatId!=null)OpenResult(balloonChatId);};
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
            window.DispatcherQueue.TryEnqueue(()=>OpenResult(chatId));
    }
    private void OpenResult(string chatId)
    {
        if(window.ExitRequested)return;
        window.OpenResult(chatId);
        Restore();
    }
    private void ShowResult(Conversation chat)
    {
        var report=new ReportText(chat.Messages[^1].Text);
        var (title,body)=ResultNotification.Format(chat,report.Plain,report.PreviewText);
        try
        {
            if(notifications!=null)
            {
                var alert=new AppNotificationBuilder().AddArgument("chat",chat.Id)
                    .AddText(title).AddText(body).BuildNotification();
                alert.Tag=chat.UnreadResultTag!;
                notifications.Show(alert);
                return;
            }
        }
        catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
        balloonChatId=chat.Id;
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
