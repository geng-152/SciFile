using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace SciFile.App.Controls;

internal sealed class DropCueAdorner : Adorner
{
    private readonly AdornerLayer _layer;
    private readonly AdornerLayer _captionLayer;
    private readonly Caption _caption;

    private DropCueAdorner(FrameworkElement target, AdornerLayer layer, FrameworkElement root,
        AdornerLayer captionLayer, string caption) : base(target)
    {
        IsHitTestVisible = false;
        _layer = layer;
        _captionLayer = captionLayer;
        _caption = new Caption(root, caption);
    }

    public static DropCueAdorner? Show(FrameworkElement target, string caption)
    {
        if (AdornerLayer.GetAdornerLayer(target) is not { } layer ||
            Window.GetWindow(target)?.Content is not FrameworkElement root ||
            AdornerLayer.GetAdornerLayer(root) is not { } captionLayer) return null;
        var cue = new DropCueAdorner(target, layer, root, captionLayer, caption);
        layer.Add(cue);
        captionLayer.Add(cue._caption);
        return cue;
    }

    public void Move(FrameworkElement surface, Point pointer) =>
        _caption.Move(surface.TranslatePoint(pointer, _caption.AdornedElement));

    public void Remove()
    {
        _captionLayer.Remove(_caption);
        _layer.Remove(this);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (ActualWidth < 24 || ActualHeight < 18) return;
        var surface = (FrameworkElement)AdornedElement;
        var accent = surface.TryFindResource("App.Focus.Brush") as Brush ?? SystemColors.HighlightBrush;
        drawingContext.DrawRoundedRectangle(null, new Pen(accent, 2),
            new Rect(1, 1, ActualWidth - 2, ActualHeight - 2), 4, 4);
    }

    // 轮廓随目标滚动，文字置于窗口层，避免被单元格或滚动视口裁掉。
    private sealed class Caption : Adorner
    {
        private readonly FormattedText _text;
        private readonly Brush _background;
        private readonly Pen _border;
        private Point _pointer;

        public Caption(FrameworkElement root, string caption) : base(root)
        {
            IsHitTestVisible = false;
            _background = root.TryFindResource("App.Popup.Background") as Brush ?? SystemColors.WindowBrush;
            _border = new Pen(root.TryFindResource("App.Card.Border") as Brush ?? SystemColors.WindowFrameBrush, 1);
            _text = new FormattedText(caption, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI, Microsoft YaHei UI"), 12,
                root.TryFindResource("App.Button.Foreground") as Brush ?? SystemColors.WindowTextBrush,
                VisualTreeHelper.GetDpi(root).PixelsPerDip)
            {
                MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
            };
        }

        public void Move(Point pointer)
        {
            if (_pointer == pointer) return;
            _pointer = pointer;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (ActualWidth < 24 || ActualHeight < 18) return;
            _text.MaxTextWidth = Math.Min(460, ActualWidth - 18);
            var size = new Size(_text.Width + 16, _text.Height + 8);
            var location = Presentation.RecordInteraction.HintPosition(_pointer, size, RenderSize);
            drawingContext.DrawRoundedRectangle(_background, _border, new Rect(location, size), 4, 4);
            drawingContext.DrawText(_text, location + new Vector(8, 4));
        }
    }
}
