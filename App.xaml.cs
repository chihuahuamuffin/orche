using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace LocalWorkbench;

public partial class App : Application
{
    internal const string DisplayName="Orche";
    private MainWindow? window;
    private Mutex? instance;
    private TrayIcon? tray;

    public App() => InitializeComponent();
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        const string defaultKey="NeonAstraWorkbench_v1";
        string key=defaultKey;
        var state=Environment.GetEnvironmentVariable("NEON_WORKBENCH_STATE");
        if(!string.IsNullOrWhiteSpace(state))
        {
            string directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(state));
            if(!directory.Equals(Core.ConversationStore.DefaultDirectory,StringComparison.OrdinalIgnoreCase))
                key+="_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())));
        }
        instance=new Mutex(false,@"Local\"+key,out bool first);
        if(!first)
        {
            // MainWindowHandle omits hidden windows. The primary tags its actual WinUI HWND.
            bool restored=false;
            EnumWindows((hwnd,_)=>{
                if(GetProp(hwnd,key)==0)return true;
                GetWindowThreadProcessId(hwnd,out uint owner);
                AllowSetForegroundWindow(owner);
                restored=PostMessage(hwnd,TrayIcon.RestoreMessage,0,0);
                return !restored;
            },0);
            if(!restored && key==defaultKey)
            {
                // A user may still be running a visible window from a pre-tray release.
                foreach(var other in Process.GetProcessesByName("LocalWorkbench"))
                {
                    using(other) if(other.Id!=Environment.ProcessId && other.MainWindowHandle!=0)
                    {
                        ShowExistingWindow(other.MainWindowHandle);break;
                    }
                }
            }
            Exit();return;
        }
        window=new MainWindow();
        var handle=WindowNative.GetWindowHandle(window);
        tray=new TrayIcon(window);
        SetProp(handle,key,1);
        window.Closed+=(_,_)=>{
            RemoveProp(handle,key);
            tray.Dispose();
            instance.Dispose();
        };
        window.Activate();
    }
    internal static void ShowExistingWindow(nint hwnd)
    {
        ShowWindow(hwnd,IsIconic(hwnd)?9:5); // SW_RESTORE for minimized windows, otherwise SW_SHOW.
        SetForegroundWindow(hwnd);
    }
    private delegate bool EnumWindow(nint hwnd,nint unused);
    internal static bool IsForegroundWindow(nint hwnd)=>GetForegroundWindow()==hwnd && !IsIconic(hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool PostMessage(nint hwnd,uint message,nint wParam,nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback,nint unused);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool SetProp(nint hwnd,string name,nint value);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint GetProp(nint hwnd,string name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint RemoveProp(nint hwnd,string name);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd,int command);
}
