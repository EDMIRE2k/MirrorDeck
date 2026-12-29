using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Serialization;
using System.Collections.Generic;

namespace MirrorDeck.Core.Models;

public enum EffectKind { Scale, Neural, Clean, Color }
public enum ChainLayout { List, Graph }

public sealed class EffectLayer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public EffectKind Kind { get; set; }
    public bool Enabled { get; set; } = true;
    public double X { get; set; } = -1;
    public double Y { get; set; } = -1;
    public ScalingSettings Scaling { get; set; } = new() { Filter = ScalingFilter.FsrEasu, Sharpness = 0 };
    public ColorSettings Color { get; set; } = new();
    public EnhancementSettings Clean { get; set; } = new() { CleanUpscalingEnabled = true };

    public EffectLayer Copy(bool duplicate = false) => new()
    {
        Id = duplicate ? Guid.NewGuid() : Id,
        Enabled = Enabled, Kind = Kind, X = X, Y = Y,
        Scaling = Scaling?.Copy() ?? new(),
        Color = Color?.Copy() ?? new(),
        Clean = Clean?.Copy() ?? new()
    };

    public PreviewRenderSettings Build()
    {
        var frame = new PreviewRenderSettings
        {
            Scaling = new() { Sharpness = 0 }, Color = new() { Bypass = true },
            Output = new() { AspectMode = AspectMode.Stretch, PreserveAspectRatio = false },
            VSyncEnabled = false
        };
        switch (Kind)
        {
            case EffectKind.Neural:
                frame.Scaling = Scaling.Copy();
                frame.Scaling.Filter = ScalingFilter.Dlss5;
                frame.Scaling.Neural.Passes = 1;
                frame.Scaling.Sharpness = 0;
                break;
            case EffectKind.Scale:
                frame.Scaling = Scaling.Copy();
                frame.Scaling.BlackBars = true;
                frame.Scaling.IntegerScaling = false;
                if (frame.Scaling.Filter == ScalingFilter.Dlss5) frame.Scaling.Filter = ScalingFilter.FsrEasu;
                frame.Scaling.DlssOutputResolution = frame.Scaling.FsrOutputResolution = DlssOutputResolution.PreviewWindow;
                frame.Scaling.XeOutputResolution = DlssOutputResolution.PreviewWindow;
                break;
            case EffectKind.Clean:
                frame.Enhancement = Clean.Copy();
                frame.Scaling.Sharpness = Scaling.Sharpness;
                frame.Scaling.Debanding = Scaling.Debanding;
                break;
            case EffectKind.Color:
                frame.Color = Color.Copy();
                break;
        }
        return frame;
    }
}

public sealed class EffectChain
{
    public const int MaxLayers = 8;
    public bool Enabled { get; set; }
    public ObservableCollection<EffectLayer> Layers { get; set; } = [];
    public ChainLayout Layout { get; set; }
    public ObservableCollection<EffectLayer> Nodes { get; set; } = [];
    public List<Guid> Route { get; set; } = [];
    [JsonIgnore] public ObservableCollection<EffectLayer> Editable => Layout == ChainLayout.Graph ? Nodes : Layers;

    private static bool Accepts(IEnumerable<EffectLayer> active, EffectKind kind) =>
        (kind != EffectKind.Scale || !active.Any(n => n.Kind == EffectKind.Scale)) &&
        (kind != EffectKind.Neural || active.Count(n => n.Kind == EffectKind.Neural) < 4);

    public bool CanAdd(EffectKind kind) => Editable.Count < MaxLayers && (Layout == ChainLayout.Graph || Accepts(Layers,kind));
    public bool CanConnect(EffectLayer node) => Accepts(Nodes.Where(n => Route.Contains(n.Id)),node.Kind);

    // A single ordered route makes cycles, dangling edges and fan-in impossible.
    // Unconnected nodes are editable and saved but never enter the GPU plan.
    public bool Connect(Guid id,int gap)
    {
        var node = Nodes.FirstOrDefault(x=>x.Id==id);
        if (node == null || gap < 0 || gap > Route.Count) return false;
        int before = Route.IndexOf(id);
        if (before == -1 && !CanConnect(node)) return false;
        if (before >= 0)
        {
            Route.RemoveAt(before);
            if (before < gap) --gap;
        }
        Route.Insert(gap,id);
        return true;
    }

    public void CopyToGraph(EffectChain source)
    {
        Nodes.Clear();
        Route.Clear();
        foreach (var layer in source.Layers.Take(MaxLayers))
        {
            var node=layer.Copy(true);
            Nodes.Add(node);
            Connect(node.Id,Route.Count);
        }
    }

    public EffectChain ForRendering()
    {
        if (Layout!=ChainLayout.Graph) return new EffectChain { Enabled=Enabled, Layers=FromList(Layers,false) };
        var graph = Copy();
        var active = new EffectChain { Enabled=Enabled };
        foreach (var id in graph.Route) active.Layers.Add(graph.Nodes.First(n=>n.Id==id));
        return active;
    }

    public EffectChain Copy()
    {
        var chain = new EffectChain
        {
            Enabled = Enabled, Layout = Enum.IsDefined(Layout) ? Layout : ChainLayout.List,
            Layers=FromList(Layers,false), Nodes=FromList(Nodes,true)
        };
        if (Route!=null)
            foreach (var id in Route.Take(MaxLayers))
                if (!chain.Route.Contains(id)) chain.Connect(id,chain.Route.Count);
        return chain;
    }

    private static ObservableCollection<EffectLayer> FromList(ObservableCollection<EffectLayer>? layers,bool graph)
    {
        ObservableCollection<EffectLayer> result = [];
        if (layers==null) return result;
        foreach (var layer in layers.Take(MaxLayers))
        {
            if (layer == null || !Enum.IsDefined(layer.Kind) || !graph && !Accepts(result,layer.Kind)) continue;
            var clone = layer.Copy();
            if (clone.Id == Guid.Empty || result.Any(l => l.Id == clone.Id)) clone.Id = Guid.NewGuid();
            if (!double.IsFinite(clone.X) || Math.Abs(clone.X)>5000) clone.X=-1;
            if (!double.IsFinite(clone.Y) || Math.Abs(clone.Y)>5000) clone.Y=-1;
            result.Add(clone);
        }
        return result;
    }

    public static EffectChain Snapshot(MirrorDeckSettings source)
    {
        var chain = new EffectChain();
        if (source.Scaling.Filter == ScalingFilter.Dlss5)
        {
            for (int i=0; i<Math.Clamp(source.Scaling.Neural.Passes,1,4); i++)
                chain.Layers.Add(new() { Kind = EffectKind.Neural, Scaling = source.Scaling.Copy() });
        }
        var scale = source.Scaling.Copy();
        if (scale.Filter == ScalingFilter.Dlss5) scale.Filter = ScalingFilter.FsrEasu;
        scale.Sharpness = 0;
        scale.Debanding = false;
        chain.Layers.Add(new() { Kind = EffectKind.Scale, Scaling = scale });
        var clean = source.Enhancement.Copy();
        chain.Layers.Add(new() { Kind = EffectKind.Clean, Clean = clean, Scaling = source.Scaling.Copy(),
            Enabled = clean.CleanUpscalingEnabled || source.Scaling.Sharpness > 0 || source.Scaling.Debanding });
        chain.Layers.Add(new() { Kind = EffectKind.Color, Color = source.Color.Copy() });
        return chain;
    }
}
