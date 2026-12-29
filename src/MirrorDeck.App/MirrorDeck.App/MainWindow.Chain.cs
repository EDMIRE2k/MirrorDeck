using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private readonly List<EffectChain> _undoChain = [];
    private Point _origin;
    private EffectLayer? _dragLayer;
    private EffectChain? _historyTarget;

    private void ChainSwitch_Click(object sender,RoutedEventArgs e)
    {
        var settings = _viewModel.Settings;
        if (settings.Chain.Enabled)
        {
            if (settings.Chain.Editable.Count==0 && settings.Chain.Layout == ChainLayout.List)
            {
                settings.Chain.Layers = EffectChain.Snapshot(settings).Layers;
            }
            settings.Enhancement.Enabled = true;
            _viewModel.SyncLatencyProcessingFlag();
        }
        RefreshPictureSettings();
        if (LayerList.SelectedIndex < 0 && LayerList.Items.Count>0) LayerList.SelectedIndex = 0;
        LayerSummary();
    }

    private void LayerTypeChanged(object sender, SelectionChangedEventArgs e) => LayerSummary();

    private void LayerSummary()
    {
        if (ChainHint == null || _viewModel == null) return;
        var chain = _viewModel.Settings.Chain;
        if (LayerList.SelectedIndex < 0 && LayerList.Items.Count>0 && ChainPage.IsSelected) LayerList.SelectedIndex=0;
        SyncGraph(chain);
        bool graph=chain.Layout==ChainLayout.Graph;
        int count = graph ? chain.Route.Count : chain.Layers.Count;
        var current = LayerList.SelectedItem as EffectLayer;
        int position = current == null ? -1 : graph ? chain.Route.IndexOf(current.Id) : LayerList.SelectedIndex;
        if (ChainUndo != null)
        {
            ChainAdd.IsEnabled = LayerType.SelectedItem is EffectKind kind && chain.CanAdd(kind);
            ChainEarlier.IsEnabled = position > 0;
            ChainLater.IsEnabled = position >= 0 && position < count-1;
            ChainCopy.IsEnabled = current != null && chain.CanAdd(current.Kind);
            ChainReset.IsEnabled = ChainRemove.IsEnabled = current != null;
            ChainUndo.IsEnabled = _historyTarget == chain && _undoChain.Count > 0;
            ChainConnect.IsEnabled = current != null && position < 0 && chain.CanConnect(current);
            ChainDetach.IsEnabled = position >= 0;
        }
        ChainHint.Text = count == 0 ? (graph ? "No connected effects  /  Standard settings active" : "No effects in this chain") :
            !_viewModel.Settings.Enhancement.Enabled ? "Image enhancements are off" :
            !chain.Enabled ? "Editing a draft   /   Standard settings active" :
            $"Live   /   {chain.Editable.Count(x=>x.Enabled && (!graph || chain.Route.Contains(x.Id)))} of {count} layers active" + (!graph && LayerList.SelectedIndex >= 0 ? $"   /   Layer {LayerList.SelectedIndex+1}" : "");
    }

    private void SelectLayer(object sender,SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != LayerList || LayerEditor == null) return;
        var layer = LayerList.SelectedItem as EffectLayer;
        LayerEditor.Visibility = layer == null ? Visibility.Collapsed : Visibility.Visible;
        EditNeural.Visibility = layer?.Kind == EffectKind.Neural ? Visibility.Visible : Visibility.Collapsed;
        EditScale.Visibility = layer?.Kind == EffectKind.Scale ? Visibility.Visible : Visibility.Collapsed;
        EditClean.Visibility = layer?.Kind == EffectKind.Clean ? Visibility.Visible : Visibility.Collapsed;
        EditColor.Visibility = layer?.Kind == EffectKind.Color ? Visibility.Visible : Visibility.Collapsed;
        UpdateScaleFields(layer?.Scaling.Filter);
        LayerSummary();
    }

    private void LayerFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateScaleFields(((ComboBox)sender).SelectedItem as ScalingFilter?);
        if (_loaded && e.AddedItems.Count != 0 && e.RemovedItems.Count != 0) SchedulePreviewSettingsPublish();
    }

    private void UpdateScaleFields(ScalingFilter? filter)
    {
        if (EditSuper == null || EditAmd == null || EditSpatial == null) return;
        EditSuper.Visibility = filter == ScalingFilter.Dlss45 ? Visibility.Visible : Visibility.Collapsed;
        EditAmd.Visibility = filter == ScalingFilter.Fsr41 ? Visibility.Visible : Visibility.Collapsed;
        if (EditIntel != null) EditIntel.Visibility = filter == ScalingFilter.XeSS ? Visibility.Visible : Visibility.Collapsed;
        EditSpatial.Visibility = filter is ScalingFilter.SharpBilinear or ScalingFilter.FsrEasu or ScalingFilter.AnimeLineArt
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LayerEnabled_Click(object sender,RoutedEventArgs e)
    {
        if (LayerList.SelectedItem is EffectLayer layer && layer.Kind == EffectKind.Neural && !_viewModel.Gpu.SupportsDlss)
        {
            layer.Enabled=false;
            ((CheckBox)sender).IsChecked = false;
            return;
        }
        RefreshLayer();
    }

    private void RefreshLayer()
    {
        var selected = LayerList.SelectedItem;
        LayerList.Items.Refresh();
        LayerList.SelectedItem = selected;
        LayerEditor.GetBindingExpression(DataContextProperty)?.UpdateTarget();
        LayerSummary();
        SchedulePreviewSettingsPublish();
    }

    private void PreserveChain()
    {
        var chain = _viewModel.Settings.Chain;
        if (_historyTarget != chain) _undoChain.Clear();
        _historyTarget = chain;
        if (_undoChain.Count == 16) _undoChain.RemoveAt(0);
        _undoChain.Add(chain.Copy());
    }

    private void LayerAction_Click(object sender,RoutedEventArgs e)
    {
        var settings = _viewModel.Settings;
        var chain = settings.Chain;
        var layers = chain.Editable;
        int index = LayerList.SelectedIndex;
        var selected = LayerList.SelectedItem as EffectLayer;
        string action = (string)((Button)sender).Tag;
        if (chain.Layout == ChainLayout.Graph && action != "Undo")
        {
            GraphEdit(action,selected);
            return;
        }
        if (action == "Undo")
        {
            if (_undoChain.Count == 0 || _historyTarget != chain) { ChainHint.Text = "No edits to undo"; return; }
            settings.Chain = _historyTarget = _undoChain[^1];
            _undoChain.RemoveAt(_undoChain.Count-1);
            RefreshPictureSettings();
        }
        else if (action == "Snapshot")
        {
            PreserveChain();
            chain.Layers = EffectChain.Snapshot(settings).Layers;
            index=0;
            RefreshPictureSettings();
        }
        else if (action == "Add" || action == "Copy" && selected != null)
        {
            var kind = action == "Add" ? (LayerType.SelectedItem as EffectKind? ?? EffectKind.Color) : selected!.Kind;
            if (!chain.CanAdd(kind))
            {
                ChainHint.Text = layers.Count >= EffectChain.MaxLayers ? "Eight layers maximum" :
                    kind == EffectKind.Scale ? "Only one scaling layer is allowed" : "Four neural layers maximum";
                return;
            }
            PreserveChain();
            var layer = action == "Copy" ? selected!.Copy(true) : new EffectLayer { Kind = kind };
            index = index < 0 ? layers.Count : index+1;
            layers.Insert(index,layer);
        }
        else if (selected != null)
        {
            if (action == "Earlier" && index>0) { PreserveChain(); layers.Move(index,index-1); index--; }
            if (action == "Later" && index<layers.Count-1) { PreserveChain(); layers.Move(index,index+1); index++; }
            if (action == "Reset") { PreserveChain(); layers[index] = new() { Kind=selected.Kind }; }
            if (action == "Remove")
            {
                PreserveChain();
                layers.RemoveAt(index);
                if (layers.Count == 0) { chain.Enabled=false; RefreshPictureSettings(); }
            }
        }
        LayerList.SelectedIndex = Math.Min(Math.Max(0,index), settings.Chain.Editable.Count-1);
        LayerSummary();
        SchedulePreviewSettingsPublish();
    }

    private void BeginLayerDrag(object sender,MouseButtonEventArgs e)
    {
        _origin = e.GetPosition(LayerList);
        _dragLayer = (e.OriginalSource as FrameworkElement)?.DataContext as EffectLayer;
    }

    private void MoveLayerDrag(object sender,MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragLayer == null) return;
        if ((e.GetPosition(LayerList)-_origin).Length < 6) return;
        var layer = _dragLayer;
        _dragLayer = null;
        DragDrop.DoDragDrop(LayerList,layer,DragDropEffects.Move);
    }

    private void DropLayer(object sender,DragEventArgs e)
    {
        if (e.Data.GetData(typeof(EffectLayer)) is not EffectLayer layer) return;
        e.Handled=true;
        var layers=_viewModel.Settings.Chain.Layers;
        int old=layers.IndexOf(layer);
        int next=(e.OriginalSource as FrameworkElement)?.DataContext is EffectLayer to ? layers.IndexOf(to) : layers.Count-1;
        if (old<0 || next<0 || old==next) return;
        PreserveChain();
        layers.Move(old,next);
        LayerList.SelectedIndex=next;
        LayerSummary();
        SchedulePreviewSettingsPublish();
    }
}
