using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Mika.Core;

namespace Mika;

public sealed partial class MainWindow
{
    FeatureHub? connection;
    bool closingConnection;

    void OpenRemote(object sender, RoutedEventArgs e)
    {
        if (CurrentSession is { } session) OpenConnection(session.Active, null);
    }

    void OpenConnection(BrowserPane pane, Entry? folder)
    {
        if (showingTool || CurrentSession?.Busy == true) return;
        bool share = folder != null;
        try
        {
            var hub = new FeatureHub(pane, folder == null ? [] : [folder]);
            ConnectionScroll.Content = hub.Build(share ? "跨设备共享" : "远程设备");
            connection = hub;
            ConnectionTitle.Text = share ? T("共享此文件夹") : T("远程设备");
            ConnectionCard.MaxWidth = share ? 440 : 720;
            ConnectionCard.HorizontalAlignment = share ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            ConnectionCard.VerticalAlignment = share ? VerticalAlignment.Stretch : VerticalAlignment.Top;
            ConnectionCard.RenderTransform = new TranslateTransform();
            showingTool = true;
            UpdateSearchOrb();
            Gear.IsEnabled = Tabs.IsEnabled = false;
            ConnectionLayer.Visibility = Visibility.Visible;
            ConnectionScroll.ChangeView(null, 0, null, true);
            Slide(ConnectionCard, share ? 80 : 0, share ? 0 : -48);
            ConnectionScroll.Focus(FocusState.Programmatic);
        }
        catch (Exception ex) { pane.Model.Error = ex.Message; }
    }

    void DismissConnection(object sender, PointerRoutedEventArgs e) => CloseConnection();
    void CloseConnectionClick(object sender, RoutedEventArgs e) => CloseConnection();

    async void CloseConnection()
    {
        if (connection == null || closingConnection) return;
        closingConnection = true;
        try
        {
            if (!await connection.TryClose()) return;
            ConnectionLayer.Visibility = Visibility.Collapsed;
            ConnectionScroll.Content = null;
            connection = null;
            showingTool = false;
            UpdateSearchOrb();
            Gear.IsEnabled = Tabs.IsEnabled = true;
            CurrentSession?.Active.FocusList();
        }
        catch (Exception ex) { ConnectionTitle.Text = ex.Message; }
        finally { closingConnection = false; }
    }
}
