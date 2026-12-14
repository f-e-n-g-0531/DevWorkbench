using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal sealed class ImageComparisonView : Grid
{
    private static readonly Brush Transparency = CreateCheckerboard();

    internal ImageComparisonView(ImagePreviewPair images, bool overlay)
    {
        Margin = new Thickness(10);
        var size = new Size(Math.Max(images.Before.Width, images.After.Width),
            Math.Max(images.Before.Height, images.After.Height));
        if (overlay)
        {
            Children.Add(CreateOverlay(images, size));
            return;
        }

        ColumnDefinitions.Add(new());
        ColumnDefinitions.Add(new() { Width = new GridLength(8) });
        ColumnDefinitions.Add(new());
        Children.Add(CreateSide("之前", images.Before, size));
        var right = CreateSide("之后", images.After, size);
        SetColumn(right, 2);
        Children.Add(right);
    }

    private static DockPanel CreateSide(string label, ImagePreviewSide side, Size size)
    {
        var panel = new DockPanel();
        panel.Children.Add(Header(label, side));
        FrameworkElement body;
        if (side.Bitmap is null)
        {
            var message = new TextBlock
            {
                Text = side.Error ?? UiText.Get("此侧没有文件"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10)
            };
            message.SetResourceReference(TextBlock.ForegroundProperty, side.Error is null ? "WorkbenchMuted" : "WorkbenchWarning");
            body = new ScrollViewer { Content = message, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }
        else
        {
            body = Fit(CreateImageLayer(side, size));
        }
        panel.Children.Add(Frame(body));
        return panel;
    }

    private static DockPanel CreateOverlay(ImagePreviewPair images, Size size)
    {
        var panel = new DockPanel();
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = 50, SmallChange = 1, LargeChange = 10,
            IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        AutomationProperties.SetName(slider, UiText.Get("调整图片叠加透明度"));
        var controls = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new());
        controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        controls.Children.Add(Header("之前", images.Before));
        SetColumn(slider, 1);
        controls.Children.Add(slider);
        var afterLabel = Header("之后", images.After);
        SetColumn(afterLabel, 2);
        controls.Children.Add(afterLabel);
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);

        var layers = new Grid { Width = size.Width, Height = size.Height };
        layers.Children.Add(CreateImageLayer(images.Before, size));
        var front = CreateImageLayer(images.After, size);
        front.Opacity = .5;
        slider.ValueChanged += (_, args) => front.Opacity = args.NewValue / 100;
        layers.Children.Add(front);
        panel.Children.Add(Frame(Fit(layers)));
        return panel;
    }

    private static TextBlock Header(string label, ImagePreviewSide side)
    {
        var header = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        header.Text = side.Bitmap is null ? UiText.Get(label) : $"{UiText.Get(label)}  {side.Width} × {side.Height}";
        if (side.Reduced)
            header.ToolTip = UiText.Get("大图已缩小预览。");
        header.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        DockPanel.SetDock(header, Dock.Top);
        return header;
    }

    private static Canvas CreateImageLayer(ImagePreviewSide side, Size size)
    {
        var canvas = new Canvas { Width = size.Width, Height = size.Height, Background = Transparency };
        canvas.Children.Add(new Image { Source = side.Bitmap, Width = side.Width, Height = side.Height, Stretch = Stretch.Fill });
        return canvas;
    }

    private static Viewbox Fit(FrameworkElement content) => new()
    {
        Child = content, Stretch = Stretch.Uniform, Margin = new Thickness(8)
    };

    private static Border Frame(UIElement body)
    {
        var border = new Border { Child = body, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), ClipToBounds = true };
        border.SetResourceReference(Border.BorderBrushProperty, "WorkbenchLine");
        border.SetResourceReference(Border.BackgroundProperty, "WorkbenchSidebar");
        return border;
    }

    private static Brush CreateCheckerboard()
    {
        var tiles = new DrawingGroup();
        tiles.Children.Add(new GeometryDrawing(Brushes.LightGray, null, new RectangleGeometry(new Rect(0, 0, 2, 2))));
        tiles.Children.Add(new GeometryDrawing(Brushes.DarkGray, null, Geometry.Parse("M0,0 H1 V1 H0 Z M1,1 H2 V2 H1 Z")));
        var brush = new DrawingBrush(tiles)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewport = new Rect(0, 0, .1, .1)
        };
        brush.Freeze();
        return brush;
    }
}
