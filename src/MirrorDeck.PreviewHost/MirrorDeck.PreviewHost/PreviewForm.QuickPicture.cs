using System;
using System.Drawing;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    private QuickPicturePanel? _quick;
    private (PreviewCommand Command,long Value)? _pendingPictureEdit;
    private volatile PictureStages _bypassed;

    // Owned by the render thread. Cache the comparison until a new snapshot
    // or a different set of stages arrives, including while paused.
    private PreviewRenderSettings? _baseLook, _comparison;
    private PreviewRenderSettings GetPictureForDisplay()
    {
        var settings = GetRenderSettingsSnapshot();
        var skipped = _bypassed;
        if (skipped == 0)
        {
            _baseLook = _comparison = null;
            return settings;
        }
        if (_baseLook != settings || _comparison?.Bypassed != skipped)
        {
            _baseLook = settings;
            _comparison = settings.WithStageBypass(skipped);
        }
        return _comparison!;
    }

    private void SetStageBypass(PictureStages stages)
    {
        if (_bypassed == stages) return;
        _bypassed = stages;
        if (!_stopping) RedrawOutput();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (_quick?.HandleKey(keyData)==true) return true;
        return base.ProcessCmdKey(ref message,keyData);
    }

    private void ToggleQuickPicture()
    {
        if (_stopping || _cinema.Locked || _statusChannel == null) return;
        if (_quick?.Visible==true) { _quick.Dismiss(); return; }
        _singleClick.Stop();
        _cinema.Conceal();
        CommitFraming();
        if (_quick == null)
        {
            _quick = new QuickPicturePanel();
            Controls.Add(_quick);
            _quick.VisibleChanged += (_,_) => { if (!_quick.Visible) SetStageBypass(0); };
            _quick.Command += (command,value) =>
            {
                if (command == PreviewCommand.CompareStage)
                {
                    SetStageBypass(_bypassed ^ (PictureStages)value);
                    RefreshQuickPicture();
                    return;
                }
                if (command is PreviewCommand.NextProfile or PreviewCommand.PrevProfile or PreviewCommand.ToggleEffects)
                    SetStageBypass(0);
                if (command == PreviewCommand.QuickPicture) { _quick.Dismiss(); return; }
                if (command == PreviewCommand.OpenSettings) _quick.Dismiss();
                SendParent(command,value);
            };
            _quick.Adjust += (command,value,commit) =>
            {
                if (_stopping) return;
                if (command == PreviewCommand.Intensity) SetStageBypass(_bypassed & ~PictureStages.Neural);
                if (command == PreviewCommand.Sharpness) SetStageBypass(_bypassed & ~PictureStages.Cleanup);
                lock (_settingsLock)
                    _renderSettings = _renderSettings.WithPictureEdit(command,value);
                _pendingPictureEdit = commit ? null : (command,value);
                RedrawOutput();
                if (commit) SendParent(command,value);
            };
        }
        if (!RefreshQuickPicture()) SendParent(PreviewCommand.OpenSettings);
    }

    private bool RefreshQuickPicture()
    {
        var reserved = _outputIndicator.Visible ? _outputIndicator.Bounds : Rectangle.Empty;
        if (_fpsOverlayLabel.Visible && _fpsOverlayLabel.Bottom <= ClientSize.Height/2)
            reserved = Rectangle.Union(reserved,_fpsOverlayLabel.Bounds);
        if (_reshadeTipPanel.Visible) HideReShadeTip();
        var current = GetRenderSettingsSnapshot();
        bool hdr = _pictureArea is { Sdr:false, HdrEffects:false } && !current.Output.HdrEffects;
        bool allowStages = !hdr && _gpuRenderer is D3D12PreviewRenderer &&
            _recorder is not { Completion.IsCompleted:false } && _camera?.Live != true;
        SetStageBypass(allowStages ? _bypassed & current.AvailableStages() : 0);
        bool shown = _quick!.ShowPicture(current,hdr,reserved,_bypassed,allowStages);
        if (!_quick.StagesVisible) SetStageBypass(0);
        return shown;
    }
}
