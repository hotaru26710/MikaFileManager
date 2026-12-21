using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class MainWindow
{
    int closeRequest;

    bool DeferClose()
    {
        if (MikaApplication.WindowsOpen.Count != 1) return false;
        if (!BrowserPane.HasFileWork && !BrowserPane.NeedsJobSave) return false;
        if (BrowserPane.Jobs.Any(j => j.State == "运行" && !j.Running.IsSet))
        {
            ExpandQueue();
            Warn(T("请先继续或取消已暂停的传输。"));
            return true;
        }
        if (PlatformJob.All.Any(j => j.Paused))
        {
            Warn(T("请先继续或取消已暂停的任务。"));
            return true;
        }

        DiscardQueue.Visibility = Visibility.Collapsed;
        CloseStatus.Text = T("文件操作完成后关闭窗口");
        if (BrowserPane.HasFileWork) CloseStrip.Visibility = Visibility.Visible;
        CompleteClose(++closeRequest, BrowserPane.PendingJobCount);
        return true;
    }

    async void CompleteClose(int request, int pending)
    {
        // Leave the native Closing event before calling Window.Close. Never block
        // the dispatcher that must finish the queue and report a conflict.
        await Task.Yield();
        while (request == closeRequest)
        {
            if (MikaApplication.WindowsOpen.Count != 1 || BrowserPane.PendingJobCount > pending)
            {
                CancelDeferredClose();
                return;
            }
            if (BrowserPane.HasFileWork)
            {
                await Task.Delay(120);
                continue;
            }
            if (BrowserPane.NeedsJobSave)
            {
                try { await BrowserPane.FlushJobsAsync(); }
                catch (Exception error)
                {
                    if (request != closeRequest) return;
                    CloseStatus.Text = T("未保存传输记录");
                    ToolTipService.SetToolTip(CloseStatus, error.Message);
                    DiscardQueue.Visibility = CloseStrip.Visibility = Visibility.Visible;
                    return;
                }
                continue;
            }
            Close();
            return;
        }
    }

    void CancelDeferredClose()
    {
        closeRequest++;
        if (CloseStrip.Visibility != Visibility.Visible) return;
        CloseStrip.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(CloseStatus, null);
    }

    void KeepOpen(object sender, RoutedEventArgs args) => CancelDeferredClose();

    void CloseWithoutSaving(object sender, RoutedEventArgs args)
    {
        if (BrowserPane.HasFileWork) { DeferClose(); return; }
        Close();
    }
}
