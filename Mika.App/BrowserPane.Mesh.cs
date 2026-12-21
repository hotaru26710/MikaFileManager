using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Mika.Core;
using System.Numerics;
using Windows.Foundation;

namespace Mika;

public sealed partial class BrowserPane
{
    static void ShowMesh(Triangle[] faces, ContentControl host, Panel options)
    {
        var canvas = new Canvas { Width = 540, Height = 540 };
        var scroll = new ScrollViewer { Content = new Viewbox { Child = canvas }, ZoomMode = ZoomMode.Enabled };
        host.Content = scroll;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var f in faces)
        {
            min = Vector3.Min(min, Vector3.Min(f.A, Vector3.Min(f.B, f.C)));
            max = Vector3.Max(max, Vector3.Max(f.A, Vector3.Max(f.B, f.C)));
        }
        float scale = 480 / Math.Max(.00001f, (max - min).Length());
        float yaw = .4f, pitch = -.3f;
        void Draw()
        {
            var matrix = Matrix4x4.CreateFromYawPitchRoll(yaw, pitch, 0);
            Vector3 Transform(Vector3 v) => Vector3.Transform((v - (min + max) / 2) * scale, matrix);
            Point Project(Vector3 v) => new(270 + v.X, 270 - v.Y);
            canvas.Children.Clear();
            foreach (var f in faces.Select(t => new Triangle(Transform(t.A), Transform(t.B), Transform(t.C)))
                .OrderBy(t => t.A.Z + t.B.Z + t.C.Z))
            {
                var normal = Vector3.Normalize(Vector3.Cross(f.B - f.A, f.C - f.A));
                if (!float.IsFinite(normal.Z)) continue;
                var light = .35f + .65f * Math.Abs(Vector3.Dot(normal, Vector3.Normalize(new Vector3(1, 2, 3))));
                var brush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(98 * light), (byte)(180 * light), (byte)(240 * light)));
                canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Polygon { Points = new PointCollection
                    { Project(f.A), Project(f.B), Project(f.C) }, Fill = brush, Stroke = brush, StrokeThickness = .5 });
            }
        }
        Tool(options, T("左转"), () => { yaw -= .3f; Draw(); });
        Tool(options, T("右转"), () => { yaw += .3f; Draw(); });
        Tool(options, T("俯仰"), () => { pitch += .3f; Draw(); });
        Tool(options, "+", () => scroll.ChangeView(null, null, Math.Min(5, scroll.ZoomFactor * 1.25f)));
        Tool(options, "−", () => scroll.ChangeView(null, null, Math.Max(.25f, scroll.ZoomFactor / 1.25f)));
        Draw();
    }
}
