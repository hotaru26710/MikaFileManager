using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Mika;

internal sealed partial class FeatureHub
{
    void Nodes(TextBox scope, TextBox query, ComboBox action)
    {
        var canvas = new Canvas { Width=520, Height=240 };
        var scroll = new ScrollViewer { Content=canvas, ZoomMode=ZoomMode.Enabled, MaxZoomFactor=2, MinZoomFactor=.5f,
            HorizontalScrollMode=ScrollMode.Enabled, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, Height=255 };
        var panel = new StackPanel { Spacing=6 };
        fields.Children.Add(new Expander { Header="节点视图 · 拖动节点，点击编辑参数", Content=panel,
            HorizontalAlignment=HorizontalAlignment.Stretch });
        var tools = new StackPanel { Orientation=Orientation.Horizontal, Spacing=4 };
        panel.Children.Add(tools);
        panel.Children.Add(scroll);
        void Tool(string text,Action run)
        {
            var b = new Button { Content=text };
            b.Click += (_,_) => run();
            tools.Children.Add(b);
        }
        var trigger = new Button { Content="扫描范围" };
        var condition = new Button();
        var yes = new Button();
        var no = new Button { Content="否 · 跳过" };
        var nodes = new[] { trigger,condition,yes,no };
        var links = new Line[3];
        for (int i=0;i<3;i++)
        {
            links[i] = new Line { Stroke=(Brush)Application.Current.Resources["MikaBrand"], StrokeThickness=2, IsHitTestVisible=false };
            canvas.Children.Add(links[i]);
        }
        void Connect()
        {
            for (int i=0;i<3;i++)
            {
                var from = nodes[i==0 ? 0 : 1];
                var to = nodes[i+1];
                links[i].X1 = Canvas.GetLeft(from)+60;
                links[i].Y1 = Canvas.GetTop(from)+24;
                links[i].X2 = Canvas.GetLeft(to)+60;
                links[i].Y2 = Canvas.GetTop(to)+24;
            }
        }
        void Layout()
        {
            for (int i=0;i<nodes.Length;i++)
            {
                Canvas.SetLeft(nodes[i],10+Math.Min(i,2)*185);
                Canvas.SetTop(nodes[i],i<2 ? 90 : i==2 ? 30 : 155);
            }
            Connect();
        }
        foreach (var node in nodes)
        {
            node.Width=120;
            node.Height=48;
            canvas.Children.Add(node);
            node.ManipulationMode=ManipulationModes.TranslateX | ManipulationModes.TranslateY;
            node.ManipulationDelta += (_,args) =>
            {
                Canvas.SetLeft(node,Math.Clamp(Canvas.GetLeft(node)+args.Delta.Translation.X,0,400));
                Canvas.SetTop(node,Math.Clamp(Canvas.GetTop(node)+args.Delta.Translation.Y,0,192));
                Connect();
                args.Handled=true;
            };
        }
        void Update()
        {
            condition.Content = new TextBlock { Text=query.Text, TextTrimming=TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(condition,query.Text);
            yes.Content = "是 · " + action.SelectedItem;
        }
        trigger.Click += (_,_) => scope.Focus(FocusState.Programmatic);
        condition.Click += (_,_) => query.Focus(FocusState.Programmatic);
        yes.Click += (_,_) => action.IsDropDownOpen=true;
        no.Click += (_,_) => { query.Text = "NOT(" + query.Text + ")"; };
        ToolTipService.SetToolTip(no,"点击反转条件");
        query.TextChanged += (_,_) => Update();
        action.SelectionChanged += (_,_) => Update();
        Tool("布局",Layout);
        Tool("−",() => scroll.ChangeView(null,null,Math.Max(.5f,scroll.ZoomFactor-.2f)));
        Tool("+",() => scroll.ChangeView(null,null,Math.Min(2,scroll.ZoomFactor+.2f)));
        Tool("加条件",() => { query.Text = "AND(" + query.Text + ",size:>0)"; query.Focus(FocusState.Programmatic); });
        Layout();
        Update();
    }
}
