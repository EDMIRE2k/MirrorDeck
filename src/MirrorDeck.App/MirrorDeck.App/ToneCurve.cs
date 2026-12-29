using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MirrorDeck.App;

public sealed class ToneCurve : Control
{
    private Slider[] _sliders = [];
    private int _selected = 2;
    private Point _origin;
    private double _initial;
    private const double Extent = 1.60;
    private Rect Plot => new(11,11,Math.Max(1,ActualWidth-22),Math.Max(1,ActualHeight-22));
    private Point Position(double x,double y) => new(Plot.Left+Plot.Width*x, Plot.Bottom-Plot.Height*(.30+y)/Extent);
    private Point Handle(int i) => Position(.25*i,.25*i+.30*_sliders[i].Value);

    public ToneCurve()
    {
        Focusable=true;
        Cursor=Cursors.SizeNS;
        ToolTip="Drag a point up or down. Use Left and Right to select, Up and Down to adjust. Double-click or Home resets a point.";
        IsKeyboardFocusedChanged += (_,_) => InvalidateVisual();
    }

    public void Attach(Slider blacks,Slider shadows,Slider middle,Slider highlights,Slider whites)
    {
        _sliders=[blacks,shadows,middle,highlights,whites];
        foreach (var slider in _sliders)
        {
            slider.ValueChanged += (_,_) => Describe();
            slider.GotKeyboardFocus += (_,_) => Select(Array.IndexOf(_sliders,slider));
        }
        Describe();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    private void Select(int index)
    {
        _selected=Math.Clamp(index,0,4);
        Describe();
    }

    private void Describe()
    {
        var item = _sliders[_selected];
        AutomationProperties.SetItemStatus(this,$"{AutomationProperties.GetName(item)} {item.Value:P0}");
        InvalidateVisual();
    }

    private static void Change(Slider slider,double value)
    {
        double next=Math.Round(Math.Clamp(value,-1,1),2);
        if (next==slider.Value) return;
        slider.SetCurrentValue(Slider.ValueProperty,next);
        slider.GetBindingExpression(Slider.ValueProperty)?.UpdateSource();
    }

    public void Reset()
    {
        foreach (var slider in _sliders) Change(slider,0);
    }

    // Quartic Bezier through the five control weights in PictureTools.hlsl.
    public double Evaluate(double x)
    {
        var a=1-x;
        return x+.30*(_sliders[0].Value*a*a*a*a+4*_sliders[1].Value*a*a*a*x+
            6*_sliders[2].Value*a*a*x*x+4*_sliders[3].Value*a*x*x*x+_sliders[4].Value*x*x*x*x);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_sliders.Length==0) return;
        _origin=e.GetPosition(this);
        Select((int)Math.Round(4*(_origin.X-Plot.Left)/Plot.Width));
        Focus();
        if (e.ClickCount>1) Change(_sliders[_selected],0);
        else if (CaptureMouse())
        {
            _initial=_sliders[_selected].Value;
            if (Math.Abs(_origin.Y-Handle(_selected).Y)>10)
            {
                _initial=Math.Clamp(_initial+(Handle(_selected).Y-_origin.Y)*Extent/(Plot.Height*.30),-1,1);
                Change(_sliders[_selected],_initial);
            }
        }
        e.Handled=true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured)
            Change(_sliders[_selected],_initial+(_origin.Y-e.GetPosition(this).Y)*Extent/(Plot.Height*.30));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled=true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_sliders.Length==0) return;
        var current=_sliders[_selected];
        double step=(Keyboard.Modifiers & ModifierKeys.Shift)!=0 ? .10 : .01;
        switch (e.Key)
        {
            case Key.Left: Select(_selected-1); break;
            case Key.Right: Select(_selected+1); break;
            case Key.Up: Change(current,current.Value+step); break;
            case Key.Down: Change(current,current.Value-step); break;
            case Key.Delete: case Key.Home: Change(current,0); break;
            default: base.OnKeyDown(e); return;
        }
        e.Handled=true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_sliders.Length!=5) return;
        var grid=new Pen(BorderBrush,1);
        var axis=new Pen(Foreground,1);
        dc.DrawRoundedRectangle(Background,null,new Rect(RenderSize),8,8);
        for (int i=0;i<5;i++)
        {
            dc.DrawLine(grid,Position(i*.25,0),Position(i*.25,1));
            dc.DrawLine(grid,Position(0,i*.25),Position(1,i*.25));
        }
        dc.PushOpacity(.38);
        dc.DrawLine(axis,Position(0,0),Position(1,1));
        axis.DashStyle=DashStyles.Dot;
        for (int i=1;i<=4;i++) dc.DrawLine(axis,Handle(i-1),Handle(i));
        dc.Pop();
        var curve = new StreamGeometry();
        using (var path=curve.Open())
        {
            path.BeginFigure(Position(0,Evaluate(0)),false,false);
            for (int i=1;i<=96;i++)
            {
                double x=i/96.0;
                path.LineTo(Position(x,Evaluate(x)),true,true);
            }
        }
        curve.Freeze();
        var accent=(Brush)FindResource("AccentBrush");
        dc.DrawGeometry(null,new Pen(accent,2.25),curve);
        var point=new Pen(Foreground,1.5);
        for (int i=0;i<5;i++)
        {
            var at=Handle(i);
            dc.DrawEllipse(accent,point,at,4.25,4.25);
            if (i==_selected && IsKeyboardFocused) dc.DrawEllipse(null,point,at,8,8);
        }
    }
}
