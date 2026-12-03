using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    private readonly DispatcherQueueTimer panTimer;
    private ScrollViewer? panTarget;
    private double panOriginY,panSpeed,panOffset;
    private long panTick;

    private void PanPressed(object sender,PointerRoutedEventArgs e)
    {
        if(panTarget!=null){StopPan();e.Handled=true;return;}
        var point=e.GetCurrentPoint(Surface);
        if(e.Pointer.PointerDeviceType!=PointerDeviceType.Mouse || !point.Properties.IsMiddleButtonPressed)return;

        for(var node=e.OriginalSource as DependencyObject;node!=null;node=VisualTreeHelper.GetParent(node))
        {
            if(node is ScrollBar or TextBox)return;
            if(node is not ScrollViewer viewer)continue;
            if(viewer.ScrollableHeight<=0 || !(viewer==ChatScroll || viewer==DetailScroll || Inside(viewer,ThreadList)))return;
            panTarget=viewer;
            panOriginY=point.Position.Y;
            panOffset=viewer.VerticalOffset;
            Canvas.SetLeft(PanAnchor,point.Position.X-PanAnchor.Width/2);
            Canvas.SetTop(PanAnchor,panOriginY-PanAnchor.Height/2);
            PanLayer.Visibility=Visibility.Visible;
            e.Handled=true;
            return;
        }
    }
    private void PanMoved(object sender,PointerRoutedEventArgs e)
    {
        if(panTarget==null || e.Pointer.PointerDeviceType!=PointerDeviceType.Mouse)return;
        double distance=e.GetCurrentPoint(Surface).Position.Y-panOriginY;
        // Work in DIPs so the dead zone and speed feel the same at different display scales.
        double beyond=Math.Max(0,Math.Abs(distance)-7);
        panSpeed=Math.CopySign(Math.Min(1900,4.5*Math.Pow(beyond,1.35)),distance);
        if(beyond==0){panTimer.Stop();return;}
        if(!panTimer.IsRunning)
        {
            panOffset=panTarget.VerticalOffset;
            panTick=Stopwatch.GetTimestamp();
            panTimer.Start();
        }
    }
    private void ScrollPan()
    {
        if(panTarget is not {} viewer)return;
        long now=Stopwatch.GetTimestamp();
        double seconds=Math.Min(0.05,Stopwatch.GetElapsedTime(panTick,now).TotalSeconds);
        panTick=now;
        panOffset=Math.Clamp(panOffset+panSpeed*seconds,0,viewer.ScrollableHeight);
        if(Math.Abs(panOffset-viewer.VerticalOffset)<0.25)return;
        if(viewer==ChatScroll)
        {
            jumpTarget=null;
            followTranscriptEnd=panOffset>=viewer.ScrollableHeight-EndTolerance;
        }
        viewer.ChangeView(null,panOffset,null,true);
    }
    private void PanExited(object sender,PointerRoutedEventArgs e)=>StopPan();
    private void StopPan()
    {
        if(panTarget==null)return;
        panTimer.Stop();
        panTarget=null;
        PanLayer.Visibility=Visibility.Collapsed;
    }
}
