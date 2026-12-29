using System;
using System.Runtime.InteropServices;
using DirectShowLib;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void HdrFrameCallback(nint buffer, int length, double timestamp);
    private HdrFrameCallback? _hdrFrameCallback;
    [DllImport("MirrorDeck.HdrCapture.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int MdCreateHdrSink(HdrFrameCallback callback, [MarshalAs(UnmanagedType.Interface)] out IBaseFilter sink);

    private void ConnectHdrSink()
    {
        _hdrFrameCallback = (buffer, length, time) =>
        {
            try { OnFrameAvailable(buffer, length, time < 0 ? double.NaN : time); }
            catch (Exception ex) { _logger.Error("HDR capture callback failed.", ex); }
        };
        DsError.ThrowExceptionForHR(MdCreateHdrSink(_hdrFrameCallback, out _sampleGrabberFilter));
        DsError.ThrowExceptionForHR(_graph!.AddFilter(_sampleGrabberFilter, "MirrorDeck raw HDR sink"));
        DsError.ThrowExceptionForHR(_builder!.RenderStream(PinCategory.Capture, MediaType.Video, _source, null, _sampleGrabberFilter));
        IPin? input = null;
        var format = new AMMediaType();
        try
        {
            input = DsFindPin.ByDirection(_sampleGrabberFilter, PinDirection.Input, 0);
            DsError.ThrowExceptionForHR(input.ConnectionMediaType(format));
            ReadHdrCaptureFormat(format);
        }
        finally { DsUtils.FreeAMMediaType(format); Release(input); }
    }

    private static void RequireP010Source(IBaseFilter source)
    {
        IPin? pin = null;
        AMMediaType? format = null;
        try
        {
            pin = DsFindPin.ByCategory(source, PinCategory.Capture, 0) ?? DsFindPin.ByDirection(source, PinDirection.Output, 0);
            if (pin is not IAMStreamConfig config) throw new NotSupportedException("The capture driver does not expose a selectable HDR format.");
            DsError.ThrowExceptionForHR(config.GetFormat(out format));
            if (format.subType != new Guid("30313050-0000-0010-8000-00aa00389b71"))
                throw new InvalidOperationException("Select a raw P010 format in Capture + Audio, or turn off HDR capture in Display.");
        }
        finally
        {
            if (format != null) DsUtils.FreeAMMediaType(format);
            Release(pin);
        }
    }
    private void ReadHdrCaptureFormat(AMMediaType media)
    {
        BitmapInfoHeader bitmap;
        long interval;
        if (media.formatPtr == 0) throw new InvalidOperationException("Missing P010 capture format.");
        if (media.formatType == FormatType.VideoInfo2)
        {
            var header = Marshal.PtrToStructure<VideoInfoHeader2>(media.formatPtr)!;
            bitmap = header.BmiHeader;
            interval = header.AvgTimePerFrame;
        }
        else if (media.formatType == FormatType.VideoInfo)
        {
            var header = Marshal.PtrToStructure<VideoInfoHeader>(media.formatPtr)!;
            bitmap = header.BmiHeader;
            interval = header.AvgTimePerFrame;
        }
        else throw new InvalidOperationException("Unsupported P010 capture header.");
        _frameWidth = Math.Abs(bitmap.Width);
        _frameHeight = Math.Abs(bitmap.Height);
        if (_frameWidth <= 0 || _frameHeight <= 0 || (_frameWidth & 1) != 0 || (_frameHeight & 1) != 0)
            throw new InvalidOperationException("P010 requires positive, even dimensions.");
        int rows = checked(_frameHeight * 3 / 2);
        _frameStride = checked(_frameWidth * 2);
        if (bitmap.ImageSize > 0 && bitmap.ImageSize % rows == 0)
            _frameStride = Math.Max(_frameStride, bitmap.ImageSize / rows);
        _frameBottomUp = false; // YUV surfaces are top-down regardless of biHeight sign.
        _framePixelFormat = CapturePixelFormat.P010Hdr10;
        if (interval > 0) _sourceFps = 10000000.0 / interval;
        var signal = GetRenderSettingsSnapshot().Output;
        _logger.Info($"Raw P010 capture, {signal.InputTransfer}, {(signal.FullRangeP010 ? "full" : "limited")} range. No RGB32 conversion.");
    }
}
