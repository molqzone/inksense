using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using InkSense.Host.Input;

namespace InkSense.Host;

public sealed class PenBoard : Control
{
    private readonly Queue<PreviewPoint> _points = new();
    private int _drag;
    private bool _curve;
    public float[] Values { get; private set; } = [0, .25f, .5f, .75f, 1];
    public event Action? Adjusted;
    public void Set(float[] values)
    {
        _curve = true;
        Values = values;
        Adjusted?.Invoke();
        InvalidateVisual();
    }

    public void Draw(PreviewPoint sample)
    {
        if (_points.Count >= 2048) _points.Dequeue();
        _points.Enqueue(sample);
        InvalidateVisual();
    }

    public void Clear() { _points.Clear(); InvalidateVisual(); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!_curve) return;
        _drag = Math.Clamp((int)Math.Round(4 * e.GetPosition(this).X / Bounds.Width), 1, 3);
        e.Pointer.Capture(this);
        OnPointerMoved(e);
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_drag == 0) return;
        Values[_drag] = Math.Clamp((float)(1 - e.GetPosition(this).Y / Bounds.Height), Values[_drag - 1], Values[_drag + 1]);
        Adjusted?.Invoke();
        InvalidateVisual();
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { _drag = 0; e.Pointer.Capture(null); }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => _drag = 0;

    public override void Render(DrawingContext dc)
    {
        double w = Bounds.Width, h = Bounds.Height;
        var blue = (IBrush)this.FindResource("AccentBrush")!;
        dc.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (!_curve)
        {
            using var clip = dc.PushClip(new Rect(Bounds.Size));
            Point? prev = null;
            foreach (var point in _points)
            {
                var pos = new Point(point.X * w, point.Y * h);
                if (point.Contact)
                {
                    var pen = new Pen(blue, .5 + 9 * point.Pressure, lineCap: PenLineCap.Round);
                    dc.DrawLine(pen, prev ?? pos, pos);
                    prev = pos;
                }
                else prev = null;
            }
            return;
        }
        var grid = new Pen((IBrush)this.FindResource("LineBrush")!);
        for (int i = 0; i <= 4; i++)
        {
            dc.DrawLine(grid, new(w * i / 4, 0), new(w * i / 4, h));
            dc.DrawLine(grid, new(0, h * i / 4), new(w, h * i / 4));
        }
        dc.DrawLine(grid, new(0, h), new(w, 0));
        var stroke = new Pen(blue, 2.2);
        Point last = new(0, h);
        float Slope(int i)
        {
            if (i == 0) return Values[1];
            if (i == 4) return 1 - Values[3];
            var a = Values[i] - Values[i-1];
            var b = Values[i+1] - Values[i];
            return a + b == 0 ? 0 : 2 * a * b / (a+b);
        }
        for (int i = 0; i < 4; i++)
        {
            for (int j = 1; j <= 40; j++)
            {
                double t = j / 40d;
                double y = Values[i] + (Values[i+1] - Values[i]) * t * t * (3 - 2 * t) +
                    t * (1-t) * ((1-t) * Slope(i) - t * Slope(i+1));
                Point current = new(w * (i+t)/4, h * (1-y));
                dc.DrawLine(stroke, last, current);
                last = current;
            }
            if (i < 3) dc.DrawEllipse(blue, new Pen(Brushes.White, 1.2), last, 5, 5);
        }
    }
}
