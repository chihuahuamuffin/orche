using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LocalWorkbench;

internal static class TaskbarBadge
{
    // ITaskbarList3 inherits the first 18 slots (including IUnknown and the thumbnail methods).
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Overlay(nint self,nint window,nint icon,[MarshalAs(UnmanagedType.LPWStr)] string description);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Initialize(nint self);
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid cls,nint outer,uint context,in Guid iid,out nint result);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    internal static void Set(nint window,int count)
    {
        if(window==0 || CoCreateInstance(new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"),0,1,
            new Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"),out var taskbar)<0)return;
        nint icon=0;
        try
        {
            var table=Marshal.ReadIntPtr(taskbar);
            if(Marshal.GetDelegateForFunctionPointer<Initialize>(Marshal.ReadIntPtr(table,3*IntPtr.Size))(taskbar)<0)return;
            if(count>0)
            {
                using var bitmap=new Bitmap(32,32);
                using var graphics=Graphics.FromImage(bitmap);
                graphics.SmoothingMode=SmoothingMode.AntiAlias;
                using var fill=new SolidBrush(Color.FromArgb(244,127,145));
                graphics.FillEllipse(fill,0,0,32,32);
                string label=count>99?"99+":count.ToString();
                using var font=new Font("Segoe UI",label.Length==1?23:label.Length==2?19:15,FontStyle.Bold,GraphicsUnit.Pixel);
                using var center=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
                graphics.DrawString(label,font,Brushes.White,new RectangleF(0,0,32,32),center);
                icon=bitmap.GetHicon();
            }
            Marshal.GetDelegateForFunctionPointer<Overlay>(Marshal.ReadIntPtr(table,18*IntPtr.Size))(
                taskbar,window,icon,count==0?"":$"안 읽은 내 멘션 {count}건");
        }
        finally{if(icon!=0)DestroyIcon(icon);Marshal.Release(taskbar);}
    }
}
