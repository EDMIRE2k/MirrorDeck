using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    public ChainLayout[] ChainLayouts { get; } = Enum.GetValues<ChainLayout>();
    private const double NodeWidth = 124, NodeHeight = 56, Step = 168;
    private record Port(int Gap,bool Output,EffectLayer? Parked = null);
    private record Wire(int Gap);
    private bool _graphSync, _fitGraph = true;
    private readonly List<(PathGeometry Line,int Gap)> _wires = [];
    private Point _pan = new(14,22);
    private Point _downAt, _startPosition;
    private double _zoom = 1;
    private Port? _link;
    private EffectLayer? _dragNode;
    private bool _panning, _movingNode;
    private Point? _pointer;
    private EffectChain CurrentChain => _viewModel.Settings.Chain;
    private static Point NodePoint(EffectLayer n) => new(n.X,n.Y);
    private const int Columns = 4;
    private static bool Reverse(int index) => index >= 0 && index/Columns%2==1;
    private static Point Slot(int index)
    {
        int column=(index+1)%Columns;
        if (Reverse(index+1)) column=Columns-1-column;
        return new(40+column*Step,20+(index+1)/Columns*86);
    }
    private Point SourcePoint => Slot(-1);
    private Point PreviewPoint => Slot(CurrentChain.Route.Count);
    private static Point OutputPort(Point p,int order) => new(p.X+(Reverse(order) ? 0 : NodeWidth),p.Y+NodeHeight/2);
    private static Point InputPort(Point p,int order) => new(p.X+(Reverse(order) ? NodeWidth : 0),p.Y+NodeHeight/2);

    private void LayoutChoiceChanged(object sender,SelectionChangedEventArgs e)
    {
        if (_graphSync || _viewModel==null || LayoutChoice.SelectedItem is not ChainLayout next || next==CurrentChain.Layout) return;
        var chain=CurrentChain;
        chain.Layout=next;
        if (next==ChainLayout.Graph && chain.Nodes.Count==0)
        {
            chain.CopyToGraph(chain.Layers.Count==0 ? EffectChain.Snapshot(_viewModel.Settings) : chain);
            ArrangeNodes();
        }
        _fitGraph=true;
        _undoChain.Clear();
        RefreshGraph(0);
    }

    private void SyncGraph(EffectChain chain)
    {
        if (_graphSync || NodePanel==null || !ChainPage.IsSelected) return;
        _graphSync=true;
        try
        {
            LayoutChoice.SelectedItem=chain.Layout;
            bool graph=chain.Layout==ChainLayout.Graph;
            if (LayerList.ItemsSource!=chain.Editable)
            {
                LayerList.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();
                if (LayerList.Items.Count>0) LayerList.SelectedIndex=0;
            }
            LayerList.Visibility=graph ? Visibility.Collapsed : Visibility.Visible;
            NodePanel.Visibility=graph ? Visibility.Visible : Visibility.Collapsed;
            if (!graph) return;
            if (chain.Nodes.Any(n=>n.X<0 || n.Y<0)) ArrangeNodes();
            if (_fitGraph) FitGraph();
            DrawGraph();
        }
        finally { _graphSync=false; }
    }

    private void RefreshGraph(int index)
    {
        _graphSync=true;
        try
        {
            LayerList.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();
            LayerList.SelectedIndex=LayerList.Items.Count==0 ? -1 : Math.Clamp(index,0,LayerList.Items.Count-1);
            LayerEditor.GetBindingExpression(DataContextProperty)?.UpdateTarget();
        }
        finally { _graphSync=false; }
        LayerSummary();
        SchedulePreviewSettingsPublish();
        SettingsEdited(this,new RoutedEventArgs());
    }

    private void ArrangeNodes()
    {
        int unused=0;
        foreach (var node in CurrentChain.Nodes)
        {
            int slot=CurrentChain.Route.IndexOf(node.Id);
            var point=slot<0 ? new Point(40+unused%Columns*Step,PreviewPoint.Y+86+(unused++/Columns)*86) : Slot(slot);
            node.X=point.X; node.Y=point.Y;
        }
        _fitGraph=true;
    }

    private void GraphEdit(string action,EffectLayer? node)
    {
        var chain=CurrentChain;
        int index=node==null ? 0 : chain.Nodes.IndexOf(node);
        int slot=node==null ? -1 : chain.Route.IndexOf(node.Id);
        if (action=="Snapshot")
        {
            PreserveChain();
            chain.CopyToGraph(EffectChain.Snapshot(_viewModel.Settings));
            index=0;
            ArrangeNodes();
        }
        else if (action=="Add" || action=="Copy" && node!=null)
        {
            if (chain.Nodes.Count>=EffectChain.MaxLayers) { GraphNotice.Text="Eight nodes maximum"; return; }
            PreserveChain();
            var added=action=="Copy" ? node!.Copy(true) : new EffectLayer { Kind=LayerType.SelectedItem as EffectKind? ?? EffectKind.Color };
            chain.Nodes.Add(added);
            index=chain.Nodes.Count-1;
            if (action=="Add") chain.Connect(added.Id,slot<0 ? chain.Route.Count : slot+1);
            ArrangeNodes();
        }
        else if (node!=null)
        {
            if (action=="Earlier" && slot>0) { PreserveChain(); chain.Connect(node.Id,slot-1); }
            if (action=="Later" && slot>=0 && slot<chain.Route.Count-1) { PreserveChain(); chain.Connect(node.Id,slot+2); }
            if (action=="Reset")
            {
                PreserveChain();
                chain.Nodes[index]=new EffectLayer { Kind=node.Kind, Id=node.Id, X=node.X, Y=node.Y };
            }
            if (action=="Remove") { PreserveChain(); chain.Route.Remove(node.Id); chain.Nodes.Remove(node); }
            if (action is "Earlier" or "Later" or "Remove") ArrangeNodes();
        }
        RefreshGraph(index);
    }

    private void GraphCommand_Click(object sender,RoutedEventArgs e)
    {
        var command=(string)((Button)sender).Tag;
        var center=new Point(GraphView.ActualWidth/2,GraphView.ActualHeight/2);
        switch (command)
        {
            case "In": ZoomGraph(1.15,center); return;
            case "Out": ZoomGraph(1/1.15,center); return;
            case "Fit": FitGraph(); return;
            case "Arrange": PreserveChain(); ArrangeNodes(); break;
            case "Connect": case "Detach":
                if (LayerList.SelectedItem is not EffectLayer node) return;
                Rewire(node,command=="Connect" ? CurrentChain.Route.Count : -1);
                return;
        }
        RefreshGraph(LayerList.SelectedIndex);
    }

    private void Rewire(EffectLayer node,int gap)
    {
        var chain=CurrentChain;
        PreserveChain();
        if (gap<0) chain.Route.Remove(node.Id);
        else if (!chain.Connect(node.Id,gap))
        {
            _undoChain.RemoveAt(_undoChain.Count-1);
            GraphNotice.Text="One scaler and up to four neural effects per path";
            return;
        }
        ArrangeNodes();
        RefreshGraph(chain.Nodes.IndexOf(node));
    }

    private void GraphResize(object sender,SizeChangedEventArgs e)
    {
        if (_viewModel!=null && GraphView.ActualWidth>0 && _fitGraph && CurrentChain.Layout==ChainLayout.Graph) FitGraph();
    }

    private void FitGraph()
    {
        _fitGraph=true;
        if (GraphView.ActualWidth<10) return;
        double width=Math.Max(PreviewPoint.X,CurrentChain.Nodes.Select(n=>n.X).DefaultIfEmpty(0).Max())+NodeWidth+40;
        double height=Math.Max(PreviewPoint.Y,CurrentChain.Nodes.Select(n=>n.Y).DefaultIfEmpty(0).Max())+NodeHeight+24;
        _zoom=Math.Clamp(Math.Min(GraphView.ActualWidth/width,GraphView.ActualHeight/height),.2,1.3);
        _pan=new Point((GraphView.ActualWidth-width*_zoom)/2,(GraphView.ActualHeight-height*_zoom)/2);
        ApplyGraphTransform();
    }

    private void ZoomGraph(double change,Point at)
    {
        _fitGraph=false;
        double before=_zoom;
        _zoom=Math.Clamp(before*change,.2,2.4);
        _pan=at-(at-_pan)*(_zoom/before);
        ApplyGraphTransform();
    }

    private void ApplyGraphTransform()
    {
        GraphWorld.RenderTransform=new MatrixTransform(_zoom,0,0,_zoom,_pan.X,_pan.Y);
        UpdateGraphNotice();
    }

    private void GraphWheel(object sender,MouseWheelEventArgs e)
    {
        ZoomGraph(e.Delta>0 ? 1.1 : 1/1.1,e.GetPosition(GraphView));
        e.Handled=true;
    }

    private void GraphKey(object sender,KeyEventArgs e)
    {
        if (e.Key==Key.Delete) GraphEdit("Remove",LayerList.SelectedItem as EffectLayer);
        else if (e.Key==Key.Escape && GraphView.IsMouseCaptured) GraphView.ReleaseMouseCapture();
        else if (e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.None) FitGraph();
        else if (e.Key is Key.Left or Key.Right)
        {
            int last=LayerList.Items.Count-1;
            if (last>=0) LayerList.SelectedIndex=Math.Clamp(LayerList.SelectedIndex+(e.Key==Key.Left ? -1 : 1),0,last);
        }
        else return;
        e.Handled=true;
    }

    private static object? Part(DependencyObject? start)
    {
        for (var hit=start;hit!=null;hit=VisualTreeHelper.GetParent(hit))
            if (hit is FrameworkElement { Tag: EffectLayer or Wire or Port } element) return element.Tag;
        return null;
    }

    private void GraphDown(object sender,MouseButtonEventArgs e)
    {
        object? part=Part(e.OriginalSource as DependencyObject);
        GraphView.Focus();
        if (e.ChangedButton==MouseButton.Right && part is EffectLayer menuNode)
        {
            LayerList.SelectedItem=menuNode;
            var menu=new ContextMenu();
            foreach (var option in new[]{("Duplicate","Copy"),("Reset","Reset"),("Remove","Remove")})
            {
                var item=new MenuItem{Header=option.Item1};
                item.Click+=(_,_)=>GraphEdit(option.Item2,menuNode);
                menu.Items.Add(item);
            }
            menu.PlacementTarget=GraphView;
            menu.IsOpen=true;
            e.Handled=true;
            return;
        }
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Middle)) return;
        _downAt=e.GetPosition(GraphView);
        if (e.ChangedButton==MouseButton.Middle || part==null)
        {
            _panning=true;
            _startPosition=_pan;
        }
        else if (part is EffectLayer node)
        {
            LayerList.SelectedItem=node;
            _dragNode=node;
            _startPosition=NodePoint(node);
        }
        else if (part is Port port) _link=port;
        else if (part is Wire cable && LayerList.SelectedItem is EffectLayer selected)
        {
            Rewire(selected,cable.Gap);
            return;
        }
        else return;
        GraphView.CaptureMouse();
        e.Handled=true;
    }

    private void GraphMove(object sender,MouseEventArgs e)
    {
        if (!GraphView.IsMouseCaptured) return;
        Vector offset=e.GetPosition(GraphView)-_downAt;
        if (_panning)
        {
            _fitGraph=false;
            _pan=_startPosition+offset;
            ApplyGraphTransform();
        }
        else if (_dragNode!=null && offset.Length>3)
        {
            if (!_movingNode) PreserveChain();
            _movingNode=true;
            _fitGraph=false;
            var p=_startPosition+offset/_zoom;
            _dragNode.X=Math.Clamp(p.X,4,3800);
            _dragNode.Y=Math.Clamp(p.Y,4,2400);
            DrawGraph();
        }
        else if (_link!=null)
        {
            _pointer=e.GetPosition(GraphWorld);
            DrawGraph();
        }
        e.Handled=true;
    }

    private void GraphUp(object sender,MouseButtonEventArgs e)
    {
        if (!GraphView.IsMouseCaptured) return;
        var point=e.GetPosition(GraphWorld);
        var target=Part(GraphWorld.InputHitTest(point) as DependencyObject);
        var link=_link;
        var node=_dragNode;
        bool moved=_movingNode;
        var cable=_wires.FirstOrDefault(w=>w.Line.StrokeContains(new Pen(Brushes.Black,20/_zoom),point));
        _movingNode=false;
        GraphView.ReleaseMouseCapture();
        if (link!=null)
        {
            if (target is EffectLayer next && link.Parked==null) Rewire(next,link.Gap);
            else if (target is EffectLayer activeNode && link.Parked!=null && CurrentChain.Route.IndexOf(activeNode.Id) is int step && step>=0)
                Rewire(link.Parked,step+(link.Output ? 0 : 1));
            else if (target is Port dest && link.Output!=dest.Output)
            {
                if (link.Parked!=null || dest.Parked!=null)
                {
                    if (link.Parked!=null && dest.Parked==null) Rewire(link.Parked,dest.Gap);
                    if (dest.Parked!=null && link.Parked==null) Rewire(dest.Parked,link.Gap);
                    return;
                }
                int gap=link.Output ? link.Gap : dest.Gap;
                int attached=link.Output ? dest.Gap : link.Gap;
                if (attached>=0 && attached<CurrentChain.Route.Count)
                    Rewire(CurrentChain.Nodes.First(n=>n.Id==CurrentChain.Route[attached]),gap);
                else if (attached==CurrentChain.Route.Count && gap<attached)
                {
                    PreserveChain();
                    CurrentChain.Route.RemoveRange(gap,attached-gap);
                    ArrangeNodes();
                    RefreshGraph(LayerList.SelectedIndex);
                }
            }
        }
        else if (node!=null && moved)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || cable.Line!=null)
            {
                _undoChain.RemoveAt(_undoChain.Count-1);
                node.X=_startPosition.X; node.Y=_startPosition.Y;
                Rewire(node,Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? -1 : cable.Gap);
            }
            else SettingsEdited(this,e);
        }
        e.Handled=true;
    }

    private void GraphCaptureLost(object sender,MouseEventArgs e)
    {
        if (_movingNode && _dragNode!=null)
        {
            _dragNode.X=_startPosition.X;
            _dragNode.Y=_startPosition.Y;
            if (_undoChain.Count>0) _undoChain.RemoveAt(_undoChain.Count-1);
        }
        _movingNode=false; _panning=false; _dragNode=null; _pointer=null; _link=null;
        if (GraphView.IsVisible) DrawGraph();
    }

    private void UpdateGraphNotice()
    {
        var chain=CurrentChain;
        var selected=LayerList.SelectedItem as EffectLayer;
        int slot=selected==null ? -1 : chain.Route.IndexOf(selected.Id);
        GraphNotice.Text=selected==null ? "Source to preview" : slot<0 ? "Disconnected" :
            $"Node {slot+1} of {chain.Route.Count}  /  {(_zoom*100):0}%";
    }

    private void DrawGraph()
    {
        var chain=CurrentChain;
        GraphWorld.Children.Clear();
        _wires.Clear();
        var route=chain.Route.Select(id=>chain.Nodes.First(n=>n.Id==id)).ToArray();
        UpdateGraphNotice();
        Point From(int gap) => OutputPort(gap==0 ? SourcePoint : NodePoint(route[gap-1]),gap);
        Point To(int gap) => InputPort(gap>=route.Length ? PreviewPoint : NodePoint(route[gap]),gap+1);
        for (int i=0;i<=route.Length;++i) DrawWire(From(i),To(i),i);
        if (_link!=null && _pointer.HasValue)
        {
            Point anchor=_link.Parked!=null ? (_link.Output ? OutputPort(NodePoint(_link.Parked),0) :
                InputPort(NodePoint(_link.Parked),0)) : _link.Output ? From(_link.Gap) : To(_link.Gap);
            DrawWire(anchor,_pointer.Value,-1);
        }
        DrawBlock(null,"Source",SourcePoint,-1,0);
        DrawBlock(null,"Preview",PreviewPoint,route.Length,-1);
        foreach (var node in chain.Nodes)
        {
            int order=chain.Route.IndexOf(node.Id);
            DrawBlock(node,node.Kind.ToString(),NodePoint(node),order,order<0 ? -1 : order+1);
        }
    }

    private void DrawWire(Point start,Point end,int gap)
    {
        bool bend=Reverse(gap)!=Reverse(gap+1);
        double distance = bend ? 36 : Math.Max(21,Math.Abs(end.X-start.X)*.45);
        Vector slope = new(Reverse(gap) ? -distance : distance,0);
        var shape=new PathFigure { StartPoint=start, IsClosed=false };
        shape.Segments.Add(new BezierSegment(start+slope,bend ? end+slope : end-slope,end,true));
        var geometry=new PathGeometry([shape]);
        if (gap>=0)
        {
            _wires.Add((geometry,gap));
            GraphWorld.Children.Add(new Path { Data=geometry, Stroke=Brushes.Transparent,StrokeThickness=16, Tag=new Wire(gap),
                Cursor=Cursors.Hand, ToolTip="Insert selected effect here" });
        }
        GraphWorld.Children.Add(new Path { Data=geometry, IsHitTestVisible=false,
            Stroke=(Brush)FindResource("AccentBrush"), StrokeThickness=2.5 });
    }

    private void DrawBlock(EffectLayer? node,string label,Point origin,int left,int right)
    {
        bool selected=node!=null && LayerList.SelectedItem==node;
        string secondary=node==null ? (left<0 ? "Input" : "Output") :
            left<0 ? "Parked" : node.Enabled ? $"Step {left+1}" : "Bypassed";
        var body=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        body.Children.Add(new TextBlock { Text=label,FontSize=17,FontWeight=FontWeights.SemiBold });
        body.Children.Add(new TextBlock { Text=secondary,FontSize=14, Foreground=(Brush)FindResource("MutedTextBrush") });
        var tile=new Border { Width=NodeWidth, Height=NodeHeight, CornerRadius=new CornerRadius(8), Padding=new Thickness(15,0,5,0),
            Background=(Brush)FindResource("PopupBrush"),BorderThickness=new Thickness(selected ? 2 : 1), Tag=node,
            BorderBrush=(Brush)FindResource(selected ? "AccentBrush" : "BorderBrushSoft"), Child=body,
            Cursor=node==null ? Cursors.Arrow : Cursors.SizeAll, ToolTip=label+" / "+secondary };
        AutomationProperties.SetName(tile,label+" "+secondary);
        void Place(FrameworkElement visual,Point p)
        {
            Canvas.SetLeft(visual,p.X); Canvas.SetTop(visual,p.Y);
            GraphWorld.Children.Add(visual);
        }
        Place(tile,origin);
        void PlacePort(int gap,bool output)
        {
            if (gap<0 && node==null) return;
            Place(new Ellipse { Width=14,Height=14,Tag=new Port(gap,output,gap<0 ? node : null),Fill=(Brush)FindResource(gap<0 ? "MutedTextBrush" : "AccentBrush"),
                Stroke=(Brush)FindResource("PopupBrush"),StrokeThickness=2, Cursor=Cursors.Cross,ToolTip=output?"Output":"Input" },
                (output ? OutputPort(origin,gap) : InputPort(origin,gap+1))-new Vector(7,7));
        }
        PlacePort(left,false);
        PlacePort(right,true);
    }
}
