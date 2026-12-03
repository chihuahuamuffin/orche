using System.Drawing;
using System.Runtime.InteropServices;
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
        ReleaseHandle();
        icon.Visible=false;
        icon.Dispose();
        menu.Dispose();
        applicationIcon?.Dispose();
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
}
