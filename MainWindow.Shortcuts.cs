using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    // Windows exposes the bracket keys as VK_OEM_4 and VK_OEM_6.
    private const VirtualKey LeftBracket = (VirtualKey)0xDB;
    private const VirtualKey RightBracket = (VirtualKey)0xDD;

    private static bool Inside(DependencyObject? element, DependencyObject region)
    {
        for (var node = element; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ContentDialog) return false;
            if (node == region) return true;
        }
        return false;
    }

    private void WindowShortcut(object sender, KeyRoutedEventArgs e)
    {
        if(panTarget!=null)
        {
            StopPan();
            if(e.OriginalKey==VirtualKey.Escape){e.Handled=true;return;}
        }
        if (!ready || closing || composingText || e.Handled) return;
        var key = e.OriginalKey;
        bool ctrl = KeyDown(VirtualKey.Control);
        if (!ctrl && key==VirtualKey.F2 && current!=null && !KeyDown(VirtualKey.Menu) && !KeyDown(VirtualKey.Shift))
        {e.Handled=true;_=RenameChat(current);return;}
        if (!ctrl && key != VirtualKey.F6) return;
        var focus = FocusManager.GetFocusedElement(Surface.XamlRoot) as DependencyObject ?? e.OriginalSource as DependencyObject;
        if (!Inside(focus, Surface)) return;

        bool shift = KeyDown(VirtualKey.Shift);
        bool alt = KeyDown(VirtualKey.Menu);
        Action? action = (ctrl, shift, alt, key) switch
        {
            (false, _, false, VirtualKey.F6) => () => CycleFocus(focus, shift),
            (true, false, false, VirtualKey.N) when current != null => () => OpenDraft(current.Project),
            (true, false, false, VirtualKey.B) => ToggleSidebar,
            (true, false, false, VirtualKey.F) when current!=null => ()=>FindInChat(),
            (true, false, false, VirtualKey.K) => FocusSearch,
            (true, false, false, VirtualKey.D) when DetailsButton.IsEnabled => ToggleChanges,
            (true, false, true, VirtualKey.B) when DetailsButton.IsEnabled => ToggleDetails,
            (true, true, false, LeftBracket) => () => JumpToThread(-1, relative: true),
            (true, true, false, RightBracket) => () => JumpToThread(1, relative: true),
            (true, false, false, >= VirtualKey.Number1 and <= VirtualKey.Number9) =>
                () => JumpToThread((int)key - (int)VirtualKey.Number1, relative: false),
            (true, true, false, VirtualKey.M) when ModelButton.IsEnabled => () => ChooseModels(ModelButton, e),
            (true, true, false, VirtualKey.A) when current != null && WritePermission.IsEnabled =>
                () => WritePermission.Focus(FocusState.Keyboard),
            (true, true, false, VirtualKey.U) when AttachButton.IsEnabled => () => PickFiles(AttachButton, e),
            (true, false, false, VirtualKey.End) when Inside(focus, ChatScroll) || Inside(focus, LatestMessageButton) || Inside(focus, UnreadMessageButton) || Inside(focus,MessageIndex) =>
                () => GoToLatestMessage(LatestMessageButton, e),
            _ => null
        };
        if (action == null) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) action();
    }

    private void FocusSearch()
    {
        if (Sidebar.Visibility != Visibility.Visible) ToggleSidebar();
        SearchBox.Focus(FocusState.Keyboard);
        SearchBox.SelectAll();
    }

    private void ToggleChanges()
    {
        if (!detailsOpen || detailMode == 2)
        {
            detailMode = 2;
            ToggleDetails();
        }
        else
        {
            detailMode = 2;
            DrawDetails();
        }
    }

    private void JumpToThread(int index, bool relative)
    {
        // The grouped view already reflects activity order, the search filter and hidden empty drafts.
        int count = ThreadList.Items.Count;
        if (relative)
        {
            int selected = ThreadList.SelectedIndex;
            index = selected < 0 ? (index > 0 ? 0 : count - 1) : selected + index;
        }
        if (index < 0 || index >= count || ThreadList.Items[index] is not SidebarEntry row) return;
        if (row.Chat != current) Switch(row.Chat);
        if (ThreadList.SelectedItem is SidebarEntry selectedRow) ThreadList.ScrollIntoView(selectedRow);
    }

    private void CycleFocus(DependencyObject? focus, bool reverse)
    {
        var regions = new List<(UIElement Region, Control Target)>();
        if (Sidebar.Visibility == Visibility.Visible) regions.Add((Sidebar, SearchBox));
        if (current?.Messages.Count > 0) regions.Add((ChatScroll, ChatScroll));
        if (Composer.IsEnabled) regions.Add((ComposerArea, Composer));
        if (detailsOpen) regions.Add((DetailsArea, TurnPicker));
        if (regions.Count == 0) return;
        int index = regions.FindIndex(r => Inside(focus, r.Region));
        if (index < 0 && (Inside(focus, LatestMessageButton) || Inside(focus, UnreadMessageButton) || Inside(focus,MessageIndex))) index = regions.FindIndex(r => r.Region == ChatScroll);
        if (index < 0 && Inside(focus,SidebarGrip)) index = regions.FindIndex(r => r.Region == Sidebar);
        int next = index < 0 ? (reverse ? regions.Count - 1 : 0)
            : (index + regions.Count + (reverse ? -1 : 1)) % regions.Count;
        regions[next].Target.Focus(FocusState.Keyboard);
    }
}
