using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Mika;

public sealed partial class BrowserPane
{
    // One pointer drag can cross panes. Keep the preview independent of the Shell data payload.
    static Entry[]? activeDrag;
    static BrowserPane? previewOwner;
    readonly DispatcherTimer modifierTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    DataPackageOperation allowed;
    bool overFolder;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    static DataPackageOperation TransferOperation(DataPackageOperation supported, bool folder)
    {
        if (activeDrag?.FirstOrDefault()?.OriginalPath != null) return DataPackageOperation.Move;
        bool ctrl = GetAsyncKeyState((int)VirtualKey.Control) < 0;
        bool shift = !folder && GetAsyncKeyState((int)VirtualKey.Shift) < 0;
        return supported & (DropTarget.ShouldCopy(folder, ctrl, shift)
            ? DataPackageOperation.Copy : DataPackageOperation.Move);
    }

    void ShowPreview(DragEventArgs e, DropPlan plan)
    {
        if (previewOwner != this)
        {
            previewOwner?.HidePreview();
            previewOwner = this;
            var first = activeDrag?.FirstOrDefault();
            DragFileIcon.Visibility = DragFileName.Visibility = Show(first != null);
            DragFileIcon.Item = first;
            DragFileName.Text = first?.Name ?? "";
            DragCount.Visibility = Show(activeDrag?.Length > 1);
            DragCount.Text = activeDrag?.Length > 1 ? $"+{activeDrag.Length - 1}" : "";
        }

        if (plan.Directory != null)
        {
            allowed = e.AllowedOperations;
            overFolder = plan.FolderTarget;
            if (!modifierTimer.IsEnabled)
            {
                modifierTimer.Tick += RefreshVerb;
                modifierTimer.Start();
            }
        }
        else StopTracking();
        SetVerb(plan.Slot < 0 ? plan.Operation : DataPackageOperation.None);
        DragFileName.MaxWidth = Math.Clamp(Root.ActualWidth - 124, 40, 245);
        var point = e.GetPosition(Root);
        DragChip.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = DragChip.DesiredSize;
        double x = point.X + 16, y = point.Y + 18;
        if (x + size.Width > Root.ActualWidth) x = point.X - size.Width - 12;
        if (y + size.Height > Root.ActualHeight) y = point.Y - size.Height - 12;
        Canvas.SetLeft(DragChip, Math.Max(0, x));
        Canvas.SetTop(DragChip, Math.Max(0, y));
    }

    void RefreshVerb(object? sender, object args) => SetVerb(TransferOperation(allowed, overFolder));

    void SetVerb(DataPackageOperation operation)
    {
        string label = operation switch
        {
            DataPackageOperation.Copy => T("复制"),
            DataPackageOperation.Move => activeDrag?.FirstOrDefault()?.OriginalPath != null ? T("恢复") : T("移动"),
            _ => ""
        };
        if (DragVerb.Text != label) DragVerb.Text = label;
        DragVerb.Visibility = Show(label.Length > 0);
        DragChip.Visibility = Show(activeDrag != null || label.Length > 0);
    }

    void StopTracking()
    {
        modifierTimer.Stop();
        modifierTimer.Tick -= RefreshVerb;
    }

    void PreviewUnloaded(object sender, RoutedEventArgs e) => HidePreview();

    void HidePreview()
    {
        StopTracking();
        DragChip.Visibility = Visibility.Collapsed;
        DragFileName.Text = "";
        if (previewOwner == this) previewOwner = null;
    }
}
