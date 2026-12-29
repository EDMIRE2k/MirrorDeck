using System;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public sealed class ColorWheel : Control
{
    private static readonly Lazy<BitmapSource> Disk = new(CreateDisk);
    private static readonly Pen Rim = new(Brushes.White,2);
    private static readonly Pen Outline = new(Brushes.Black,4);

    public static readonly DependencyProperty BiasProperty = DependencyProperty.Register(
        nameof(Bias),typeof(ColorBias),typeof(ColorWheel),new FrameworkPropertyMetadata(
            default(ColorBias), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault |
            FrameworkPropertyMetadataOptions.AffectsRender, (s,e) => ((ColorWheel)s).Describe()));
    public static readonly DependencyProperty ValueTextProperty = DependencyProperty.Register(
        nameof(ValueText),typeof(string),typeof(ColorWheel),new PropertyMetadata("Neutral"));
    public ColorBias Bias { get => (ColorBias)GetValue(BiasProperty); set => SetValue(BiasProperty,value); }
    public string ValueText => (string)GetValue(ValueTextProperty);
    public event EventHandler? Edited;

    public ColorWheel()
    {
        Cursor = Cursors.Cross;
        Focusable = true;
        MaxWidth = 142;
        Height = 142;
        ToolTip = "Drag or use arrow keys. Double-click or press Home to reset.";
        IsKeyboardFocusedChanged += (_,_) => InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    private double Radius => Math.Max(1,Math.Min(ActualWidth,ActualHeight)/2-9);
    private Point Center => new(ActualWidth/2,ActualHeight/2);

    private void Describe()
    {
        var p = Bias.Clamped();
        double angle = Math.Atan2(p.Y,p.X)*180/Math.PI;
        double amount = Math.Sqrt(p.X*p.X+p.Y*p.Y);
        SetValue(ValueTextProperty, amount < .001 ? "Neutral" :
            $"{Math.Round((angle+360)%360)%360:0}\u00b0   {amount:P0}");
        System.Windows.Automation.AutomationProperties.SetItemStatus(this,ValueText);
    }

    public void SetBias(ColorBias value)
    {
        var next = value.Clamped();
        if (Bias == next) return;
        SetCurrentValue(BiasProperty,next);
        GetBindingExpression(BiasProperty)?.UpdateSource();
        Edited?.Invoke(this,EventArgs.Empty);
    }

    private void Pick(Point point) => SetBias(new((point.X-Center.X)/Radius,(Center.Y-point.Y)/Radius));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        if ((point-Center).Length > Radius+6) return;
        Focus();
        if (e.ClickCount > 1) SetBias(default);
        else if (CaptureMouse()) Pick(point);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) Pick(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var p = Bias.Clamped();
        double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? .01 : .04;
        switch (e.Key)
        {
            case Key.Up: SetBias(p with { Y=p.Y+step }); break;
            case Key.Down: SetBias(p with { Y=p.Y-step }); break;
            case Key.Right: SetBias(p with { X=p.X+step }); break;
            case Key.Left: SetBias(p with { X=p.X-step }); break;
            case Key.Home: case Key.Delete: SetBias(default); break;
            default: base.OnKeyDown(e); return;
        }
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var p = Bias.Clamped();
        var center = Center;
        double r = Radius;
        dc.DrawImage(Disk.Value,new Rect(center.X-r,center.Y-r,r*2,r*2));
        if (IsKeyboardFocused) dc.DrawEllipse(null,new Pen((Brush)FindResource("AccentBrush"),2),center,r+5,r+5);
        dc.DrawEllipse(Brushes.White,null,center,1.5,1.5);
        var cursor = new Point(center.X+p.X*r,center.Y-p.Y*r);
        dc.DrawEllipse(null,Outline,cursor,5,5);
        dc.DrawEllipse(null,Rim,cursor,5,5);
    }

    // Same three axes as the shader. Cache one small color field for all
    // layers; only the position of the handle changes while dragging.
    private static BitmapSource CreateDisk()
    {
        const int n=320;
        var pixels = new byte[n*n*4];
        static byte Channel(double v) => (byte)Math.Clamp(Math.Round(155+120*v),0,255);
        for (int j=0,i=0;j<n;j++)
        for (int k=0;k<n;k++,i+=4)
        {
            double x=(2.0*k+1)/n-1, y=1-(2.0*j+1)/n;
            double d=Math.Sqrt(x*x+y*y);
            if (d>1) continue;
            pixels[i]=Channel(-.5*x-.8660254*y);
            pixels[i+1]=Channel(-.5*x+.8660254*y);
            pixels[i+2]=Channel(x);
            pixels[i+3]=(byte)Math.Min(255,(1-d)*n*128);
        }
        var bitmap = BitmapSource.Create(n,n,96,96,PixelFormats.Bgra32,null,pixels,n*4);
        bitmap.Freeze();
        return bitmap;
    }
}
