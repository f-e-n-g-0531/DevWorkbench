using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal enum ImageComparisonMode { SideBySide, Overlay, Wipe, Difference }

internal sealed class ImageComparisonView : Grid
{
    private static readonly Brush Transparency = CreateCheckerboard();
    private readonly WrapPanel _tools = new() { Margin = new Thickness(0, 0, 0, 8) };
    private readonly Grid _body = new();
    private readonly List<Viewport> _viewports = [];
    private readonly TextBlock _zoomLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private TextBlock? _differenceLabel;
    private Button? _locateButton;
    private ImagePreviewPair _images;
    private ImageComparisonMode _mode;
    private ImagePixelDifference? _difference;
    private CancellationTokenSource? _differenceRequest;
    private Size _imageSize;
    private Point _center;
    private double? _zoom;
    private double _overlay = .5;
    private double _wipe = .5;

    internal ImageComparisonView(ImagePreviewPair images, ImageComparisonMode mode)
    {
        _images = images;
        _mode = mode;
        _imageSize = ImageSize(images);
        _center = new(_imageSize.Width / 2, _imageSize.Height / 2);
        Margin = new Thickness(10);
        _tools.Children.Add(CreateButton("−", "缩小图片", () => ChangeZoom(.8)));
        _tools.Children.Add(CreateButton("+", "放大图片", () => ChangeZoom(1.25)));
        _tools.Children.Add(CreateButton("1:1", "按预览像素查看", ActualSize));
        _tools.Children.Add(CreateButton("适应窗口", "适应窗口", Fit));
        _tools.Children.Add(_zoomLabel);
        var layout = new DockPanel();
        DockPanel.SetDock(_tools, Dock.Top);
        layout.Children.Add(_tools);
        layout.Children.Add(_body);
        Children.Add(layout);
        BuildView();
    }

    internal void Show(ImagePreviewPair images, ImageComparisonMode mode)
    {
        if (ReferenceEquals(_images, images) && _mode == mode)
            return;
        if (!ReferenceEquals(_images, images))
        {
            CancelAnalysis();
            _difference = null;
            _images = images;
            _imageSize = ImageSize(images);
            if (_zoom is null)
                _center = new(_imageSize.Width / 2, _imageSize.Height / 2);
            else
                ClampCenter();
        }
        _mode = mode;
        BuildView();
    }

    internal void CancelAnalysis() => _differenceRequest?.Cancel();

    private static Size ImageSize(ImagePreviewPair images) => new(
        Math.Max(1, Math.Max(images.Before.Width, images.After.Width)),
        Math.Max(1, Math.Max(images.Before.Height, images.After.Height)));

    private void BuildView()
    {
        _viewports.Clear();
        _body.Children.Clear();
        _body.ColumnDefinitions.Clear();
        _differenceLabel = null;
        _locateButton = null;

        _tools.Visibility = _images.Before.Bitmap is not null || _images.After.Bitmap is not null
            ? Visibility.Visible : Visibility.Collapsed;

        switch (_mode)
        {
            case ImageComparisonMode.SideBySide:
                _body.ColumnDefinitions.Add(new());
                _body.ColumnDefinitions.Add(new() { Width = new GridLength(8) });
                _body.ColumnDefinitions.Add(new());
                _body.Children.Add(CreateSide("之前", _images.Before));
                var right = CreateSide("之后", _images.After);
                SetColumn(right, 2);
                _body.Children.Add(right);
                break;
            case ImageComparisonMode.Overlay:
            case ImageComparisonMode.Wipe:
                _body.Children.Add(CreateBlendView());
                break;
            case ImageComparisonMode.Difference:
                _body.Children.Add(CreateDifferenceView());
                break;
        }
        RefreshViewports();
    }

    private DockPanel CreateSide(string label, ImagePreviewSide side)
    {
        var panel = new DockPanel();
        panel.Children.Add(Header(label, side));
        FrameworkElement body = side.Bitmap is not null ? CreateViewport(side) : CreateMissingImageMessage(side);
        panel.Children.Add(Frame(body));
        return panel;
    }

    private DockPanel CreateBlendView()
    {
        var panel = new DockPanel();
        var isWipe = _mode == ImageComparisonMode.Wipe;
        var slider = new Slider
        {
            Maximum = 100, Value = (isWipe ? _wipe : _overlay) * 100, SmallChange = 1, LargeChange = 10,
            IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0)
        };
        AutomationProperties.SetName(slider, UiText.Get(isWipe ? "调整图片擦拭位置" : "调整图片叠加透明度"));
        slider.ValueChanged += (_, args) =>
        {
            if (isWipe)
                _wipe = args.NewValue / 100;
            else
                _overlay = args.NewValue / 100;
            RefreshViewports();
        };
        var controls = new Grid();
        controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new());
        controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        controls.Children.Add(Header("之前", _images.Before));
        SetColumn(slider, 1);
        controls.Children.Add(slider);
        var afterLabel = Header("之后", _images.After);
        SetColumn(afterLabel, 2);
        controls.Children.Add(afterLabel);
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);
        panel.Children.Add(Frame(CreateViewport()));
        return panel;
    }

    private DockPanel CreateDifferenceView()
    {
        var panel = new DockPanel();
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        _locateButton = CreateButton("定位差异", "定位差异", LocateDifference);
        _differenceLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        _differenceLabel.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        bar.Children.Add(_locateButton);
        bar.Children.Add(_differenceLabel);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        panel.Children.Add(Frame(CreateViewport()));
        UpdateDifferenceStatus();
        if (_difference is null && (_differenceRequest is null || _differenceRequest.IsCancellationRequested))
            ComputeDifference();
        return panel;
    }

    private async void ComputeDifference()
    {
        using var request = new CancellationTokenSource();
        _differenceRequest = request;
        var images = _images;
        try
        {
            var difference = await Task.Run(() => ImagePixelDifference.Create(images, request.Token), request.Token);
            if (request.IsCancellationRequested)
                return;
            _difference = difference;
            UpdateDifferenceStatus();
            RefreshViewports();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (!request.IsCancellationRequested && _differenceLabel is not null)
                _differenceLabel.SetText(() => UiText.Get("无法计算图片差异。"));
        }
        finally
        {
            if (ReferenceEquals(_differenceRequest, request))
                _differenceRequest = null;
        }
    }

    private void UpdateDifferenceStatus()
    {
        if (_differenceLabel is null || _locateButton is null)
            return;
        _locateButton.IsEnabled = _difference is { Changed: > 0 };
        _differenceLabel.SetText(() => _difference switch
        {
            null => UiText.Get("正在比较像素…"),
            { Changed: 0, Sampled: true } => UiText.Get("预览像素相同"),
            { Changed: 0 } => UiText.Get("像素相同"),
            { Sampled: true } diff => UiText.Format("{0:N0} 个预览像素变化", diff.Changed),
            { } diff => UiText.Format("{0:N0} 个像素变化", diff.Changed)
        });
    }

    private Viewport CreateViewport(ImagePreviewSide? side = null)
    {
        var viewport = new Viewport(this, side)
        {
            ClipToBounds = true, Cursor = Cursors.Hand, Focusable = true
        };
        viewport.SetBinding(ToolTipProperty, UiText.Bind(() => UiText.Get("滚轮缩放，按住左键拖动")));
        viewport.SetBinding(AutomationProperties.NameProperty, UiText.Bind(() => UiText.Get("图片对比")));
        _viewports.Add(viewport);
        viewport.SizeChanged += (_, _) => RefreshViewports();
        viewport.MouseWheel += (_, args) =>
        {
            ChangeZoom(Math.Pow(1.25, args.Delta / 120d), viewport, args.GetPosition(viewport));
            args.Handled = true;
        };
        Point previous = default;
        viewport.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 2)
                Fit();
            else
            {
                viewport.Focus();
                previous = args.GetPosition(viewport);
                viewport.CaptureMouse();
            }
            args.Handled = true;
        };
        viewport.MouseMove += (_, args) =>
        {
            if (!viewport.IsMouseCaptured)
                return;
            var next = args.GetPosition(viewport);
            Pan(previous - next);
            previous = next;
        };
        viewport.MouseLeftButtonUp += (_, _) => viewport.ReleaseMouseCapture();
        viewport.KeyDown += (_, args) =>
        {
            switch (args.Key)
            {
                case Key.Left: Pan(new Vector(-32, 0)); break;
                case Key.Right: Pan(new Vector(32, 0)); break;
                case Key.Up: Pan(new Vector(0, -32)); break;
                case Key.Down: Pan(new Vector(0, 32)); break;
                case Key.OemPlus or Key.Add: ChangeZoom(1.25); break;
                case Key.OemMinus or Key.Subtract: ChangeZoom(.8); break;
                case Key.D0 or Key.NumPad0: Fit(); break;
                default: return;
            }
            args.Handled = true;
        };
        return viewport;
    }

    private double CameraScale => _zoom ?? FitScale(_imageSize);

    private double FitScale(Size target)
    {
        var available = _viewports.Where(viewport => viewport.ActualWidth > 16 && viewport.ActualHeight > 16)
            .Select(viewport => Math.Min((viewport.ActualWidth - 16) / target.Width, (viewport.ActualHeight - 16) / target.Height));
        return available.DefaultIfEmpty(1).Min();
    }

    private void Fit()
    {
        _zoom = null;
        _center = new(_imageSize.Width / 2, _imageSize.Height / 2);
        RefreshViewports();
    }

    private double PixelScale => 1d / Math.Max(1d, Math.Max(
        Math.Max(PreviewScale(_images.Before), PreviewScale(_images.After)),
        _mode == ImageComparisonMode.Difference && _difference is { } diff
            ? Math.Max(_imageSize.Width / diff.Bitmap.PixelWidth, _imageSize.Height / diff.Bitmap.PixelHeight) : 1d))
        / VisualTreeHelper.GetDpi(this).DpiScaleX;

    private static double PreviewScale(ImagePreviewSide side) => side.Bitmap is { } bitmap
        ? Math.Max((double)side.Width / bitmap.PixelWidth, (double)side.Height / bitmap.PixelHeight)
        : 1d;

    private void ActualSize()
    {
        _zoom = PixelScale;
        RefreshViewports();
    }

    private void ChangeZoom(double factor, Viewport? viewport = null, Point pointer = default)
    {
        var current = CameraScale;
        var target = Math.Clamp(current * factor, Math.Min(.025, FitScale(_imageSize)), Math.Max(current, 16 * PixelScale));
        if (viewport is not null)
        {
            var cursorOffset = pointer - new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2);
            _center += cursorOffset * (1 / current - 1 / target);
        }
        _zoom = target;
        ClampCenter();
        RefreshViewports();
    }

    private void Pan(Vector offset)
    {
        var current = CameraScale;
        _center += offset / current;
        _zoom = current;
        ClampCenter();
        RefreshViewports();
    }

    private void ClampCenter()
    {
        _center.X = Math.Clamp(_center.X, 0, _imageSize.Width);
        _center.Y = Math.Clamp(_center.Y, 0, _imageSize.Height);
    }

    private void LocateDifference()
    {
        if (_difference is not { Changed: > 0 } diff)
            return;
        _center = new(diff.Bounds.X + diff.Bounds.Width / 2, diff.Bounds.Y + diff.Bounds.Height / 2);
        _zoom = Math.Min(FitScale(new Size(diff.Bounds.Width + 16, diff.Bounds.Height + 16)), 8 * PixelScale);
        RefreshViewports();
    }

    private void RefreshViewports()
    {
        _zoomLabel.Text = UiText.Format("{0:0.#}%", CameraScale / PixelScale * 100);
        foreach (var viewport in _viewports)
        {
            RenderOptions.SetBitmapScalingMode(viewport, CameraScale >= PixelScale ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
            viewport.InvalidateVisual();
        }
    }

    private static Button CreateButton(string caption, string description, Action clicked)
    {
        var button = new Button { MinWidth = 27, Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(0, 0, 4, 0) };
        button.SetBinding(ContentControl.ContentProperty, UiText.Bind(() => UiText.Get(caption)));
        button.SetBinding(ToolTipProperty, UiText.Bind(() => UiText.Get(description)));
        button.SetBinding(AutomationProperties.NameProperty, UiText.Bind(() => UiText.Get(description)));
        button.Click += (_, _) => clicked();
        return button;
    }

    private static ScrollViewer CreateMissingImageMessage(ImagePreviewSide side)
    {
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10)
        };
        message.SetText(() => side.Error ?? UiText.Get("此侧没有文件"));
        message.SetResourceReference(TextBlock.ForegroundProperty, side.Error is null ? "WorkbenchMuted" : "WorkbenchWarning");
        return new ScrollViewer { Content = message, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static TextBlock Header(string label, ImagePreviewSide side)
    {
        var header = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        header.SetText(() => side.Bitmap is null ? UiText.Get(label) : $"{UiText.Get(label)}  {side.Width} × {side.Height}");
        if (side.Reduced)
            header.SetBinding(ToolTipProperty, UiText.Bind(() => UiText.Get("大图已缩小预览。")));
        header.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        DockPanel.SetDock(header, Dock.Top);
        return header;
    }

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
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 18, 18)
        };
        brush.Freeze();
        return brush;
    }

    private sealed class Viewport(ImageComparisonView owner, ImagePreviewSide? side) : FrameworkElement
    {
        protected override void OnRender(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            var scale = owner.CameraScale;
            var origin = new Point(ActualWidth / 2 - owner._center.X * scale, ActualHeight / 2 - owner._center.Y * scale);
            var canvas = new Rect(origin, new Size(owner._imageSize.Width * scale, owner._imageSize.Height * scale));
            context.DrawRectangle(Transparency, null, canvas);
            if (side is not null)
            {
                DrawSide(side, false);
                return;
            }
            if (owner._mode == ImageComparisonMode.Difference)
            {
                if (owner._difference is { } diff)
                    context.DrawImage(diff.Bitmap, canvas);
                return;
            }

            DrawSide(owner._images.Before, false);
            if (owner._mode == ImageComparisonMode.Overlay)
            {
                context.PushOpacity(owner._overlay);
                DrawSide(owner._images.After, true);
                context.Pop();
            }
            else
            {
                var split = canvas.Right - canvas.Width * owner._wipe;
                context.PushClip(new RectangleGeometry(new Rect(split, canvas.Top, canvas.Right - split, canvas.Height)));
                DrawSide(owner._images.After, true);
                context.Pop();
                if (owner._wipe is > 0 and < 1)
                {
                    var border = new Rect(split - 1, canvas.Top, 2, canvas.Height);
                    context.DrawRectangle(Brushes.White, null, border);
                    context.DrawRectangle(Brushes.Black, null, new Rect(split, canvas.Top, 1, canvas.Height));
                }
            }

            void DrawSide(ImagePreviewSide image, bool clear)
            {
                if (clear)
                    context.DrawRectangle(Transparency, null, canvas);
                if (image.Bitmap is { } bitmap)
                    context.DrawImage(bitmap, new Rect(origin, new Size(image.Width * scale, image.Height * scale)));
            }
        }
    }
}
