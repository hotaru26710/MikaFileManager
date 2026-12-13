using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;
using Mika.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    readonly Dictionary<string, (Expander Group, Button Button, string Glyph, string Hint)> tools = [];
    FeatureHub? feature;
    string? currentPage;
    bool switchingPage;
    internal bool CenterOpen => currentPage != null;

    void CreateCenters()
    {
        void Group(string title, string glyph, params (string Name, string Glyph, string Hint)[] pages)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            header.Children.Add(new FontIcon { Glyph = glyph, FontSize = 18 });
            header.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var children = new StackPanel { Spacing = 2, Padding = new Thickness(4, 4, 4, 6) };
            var group = new Expander
            {
                Header = header, Content = children, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(group, title);
            group.Expanding += (_, _) => AnimatePage(children, 6);
            Centers.Children.Add(group);
            foreach (var page in pages)
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                item.Children.Add(new FontIcon { Glyph = page.Glyph, FontSize = 15 });
                item.Children.Add(new TextBlock { Text = page.Name, VerticalAlignment = VerticalAlignment.Center });
                var button = new Button
                {
                    Content = item, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(17, 7, 6, 7),
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
                };
                AutomationProperties.SetName(button, page.Name);
                ToolTipService.SetToolTip(button, page.Hint);
                button.Click += async (_, _) => await OpenHub(page.Name);
                children.Children.Add(button);
                tools.Add(page.Name, (group, button, page.Glyph, page.Hint));
            }
        }
        Group("功能中心", "\uE80F",
            ("文件时光机", "\uE823", "浏览操作时间线，管理快照与恢复策略。"),
            ("智能磁盘管家", "\uEDA2", "分析空间占用、重复文件和相似图片。"),
            ("工作空间", "\uE8B7", "组织文件引用、标签与动态集合，保存分栏布局。"),
            ("文件自动化", "\uE713", "配置触发条件与动作，在执行前预演影响范围。"),
            ("依赖分析", "\uE8F0", "查找静态引用与缺失依赖，评估删除风险。"),
            ("AI 助手", "\uE8BD", "按需启用问答、自然语言检索和规则草稿。"),
            ("插件管理", "\uE74C", "安装本地插件，管理筛选权限。"),
            ("任务中心", "\uE9D9", "管理后台任务、执行优先级与记录上限。"));
    }

    internal void AnimatePage(UIElement element, float distance)
    {
        if (!motion.AnimationsEnabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(.15f,.8f),new Vector2(.25f,1));
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0, new Vector3(0,distance,0));
        slide.InsertKeyFrame(1, Vector3.Zero, ease);
        slide.Duration = TimeSpan.FromMilliseconds(220);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, .2f);
        fade.InsertKeyFrame(1, 1, ease);
        fade.Duration = TimeSpan.FromMilliseconds(165);
        visual.StartAnimation("Translation", slide);
        visual.StartAnimation("Opacity", fade);
    }


    async Task OpenHub(string page)
    {
        if (switchingPage) return;
        var selected = tools[page];
        selected.Group.IsExpanded = true;
        if (Layout.DisplayMode == SplitViewDisplayMode.Overlay) Layout.IsPaneOpen = false;
        if (currentPage == page) { ReturnToFiles.Focus(FocusState.Programmatic); return; }
        switchingPage = true;
        try
        {
            if (!await ReleasePage()) return;
            ClosePreview();
            currentPage = page;
            selected.Button.Style = (Style)Root.Resources["ActivePlace"];
            AutomationProperties.SetItemStatus(selected.Button, "当前页");
            CenterTitle.Text = page;
            CenterHint.Text = selected.Hint;
            CenterIcon.Glyph = selected.Glyph;
            CenterContext.Text = "功能中心" + "   /   " + Model.Current;
            BrowserBar.Visibility = Sheet.Visibility = Visibility.Collapsed;
            CenterBar.Visibility = CenterView.Visibility = Visibility.Visible;
            feature = new FeatureHub(this, Files.SelectedItems.Cast<Entry>().ToArray());
            CenterContent.Content = feature.Build(page);
            CenterScroll.ChangeView(null, 0, null, true);
            ReturnToFiles.Focus(FocusState.Programmatic);
            AnimatePage(CenterBody, 14);
        }
        catch (Exception ex)
        {
            CenterContent.Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap };
        }
        finally { switchingPage = false; }
    }

    async Task<bool> ReleasePage()
    {
        if (feature != null && !await feature.TryClose()) return false;
        feature = null;
        if (currentPage != null)
        {
            var button = tools[currentPage].Button;
            button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
            AutomationProperties.SetItemStatus(button, "");
        }
        CenterContent.Content = null;
        currentPage = null;
        return true;
    }

    async void ReturnToBrowser(object sender, RoutedEventArgs args) => await LeaveCenter();

    internal async Task<bool> LeaveCenter()
    {
        if (switchingPage) return false;
        if (!CenterOpen) return true;
        switchingPage = true;
        try
        {
            if (!await ReleasePage()) return false;
            CenterView.Visibility = CenterBar.Visibility = Visibility.Collapsed;
            Sheet.Visibility = BrowserBar.Visibility = Visibility.Visible;
            AnimatePage(Sheet, -8);
            FocusList();
            return true;
        }
        catch (Exception ex) { CenterHint.Text = ex.Message; return false; }
        finally { switchingPage = false; }
    }
}
