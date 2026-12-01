using System.Runtime.InteropServices;
using DirectN;
using KHVideoSwitcher.Diagnostics;

namespace KHVideoSwitcher.Video;

/// <summary>What a <see cref="PtzCompositor.Render"/> pass should produce.</summary>
[Flags]
public enum RenderOutputs
{
    None = 0,

    /// <summary>Full 1920x1080 program frame (the virtual camera's output).</summary>
    Program = 1,

    /// <summary>Half-size program frame for the on-screen PROGRAM pane.</summary>
    ProgramPane = 2,

    /// <summary>Half-size preview frame for the on-screen PREVIEW pane.</summary>
    PreviewPane = 4,
}

/// <summary>
/// Renders program and preview frames via Direct2D.
/// Inputs: the camera wide shot and (optionally) the captured media frame.
/// Scenes: Camera (PTZ crop), Media (aspect-filled fullscreen), OverShoulder
/// (camera + media inset). Crossfades layer the incoming scene with opacity.
///
/// PERFORMANCE: drawing happens on the GPU (Direct2D on a Direct3D 11
/// texture) whenever a hardware device is available; only if that fails does
/// it fall back to Direct2D's CPU rasterizer. Everything a tick needs is drawn
/// in ONE pass into one "atlas" texture:
///
///   +-------------------------------+  y = 0
///   |   program, 1920x1080          |
///   +---------------+---------------+  y = 1080
///   | program pane  | preview pane  |
///   |   960x540     |   960x540     |
///   +---------------+---------------+  y = 1620
///
/// and only the regions actually wanted (see <see cref="RenderOutputs"/>) are
/// read back to the CPU. The on-screen panes are drawn straight from the
/// sources at half size rather than downscaled on the CPU, so the UI thread
/// only ever copies 2 MB pane frames instead of 8 MB full frames.
///
/// Threading: SetCameraFrame / SetMediaFrame / Render run on one thread (the
/// compose thread). The Copy*To methods may be called from any thread.
/// </summary>
public sealed class PtzCompositor : IDisposable
{
    public const int OutWidth = 1920;
    public const int OutHeight = 1080;
    public const int OutBytes = OutWidth * OutHeight * 4;

    public const int PaneWidth = OutWidth / 2;
    public const int PaneHeight = OutHeight / 2;
    public const int PaneBytes = PaneWidth * PaneHeight * 4;

    private const int AtlasWidth = OutWidth;
    private const int AtlasHeight = OutHeight + PaneHeight;
    private const int PaneTop = OutHeight;
    private const int ProgramPaneLeft = 0;
    private const int PreviewPaneLeft = PaneWidth;

    // Over-the-shoulder layout: camera fullscreen, media inset top-right.
    // Settable at runtime (Settings window); read on the compose thread.
    public double InsetWidthFraction { get; set; } = 0.42;
    public double InsetMarginRight { get; set; } = 56;
    public double InsetMarginTop { get; set; } = 72;

    /// <summary>
    /// When true, OVER-THE-SHOULDER shifts the camera view left by roughly
    /// <see cref="InsetShiftFraction"/> of the output width so the media inset
    /// (top-right) doesn't cover the subject.
    /// </summary>
    public bool ShiftCameraForInset { get; set; }

    /// <summary>How far to shift, as a fraction of the output width. Settable at runtime (Settings window).</summary>
    public double InsetShiftFraction { get; set; } = 0.05;

    /// <summary>Fill color (0..1 linear RGB) for the space revealed off-camera when the frame shifts for the inset.</summary>
    public (float R, float G, float B) BackgroundColor { get; set; } = (0f, 0f, 0f);

    /// <summary>When true, draws a thin outline around the OTS media inset box.</summary>
    public bool BorderEnabled { get; set; }

    /// <summary>Outline color (0..1 linear RGB) for the OTS media inset box.</summary>
    public (float R, float G, float B) BorderColor { get; set; } = (0f, 0f, 0f);

    private const float InsetBorderThicknessPx = 3f;

    private readonly object _outputLock = new();
    private readonly byte[] _output = new byte[OutBytes];
    private readonly byte[] _programPane = new byte[PaneBytes];
    private readonly byte[] _previewPane = new byte[PaneBytes];
    private int _previewPaneWidth;
    private int _previewPaneHeight;
    private bool _previewPaneRaw;
    private bool _hasOutput;
    private bool _hasProgramPane;
    private bool _hasPreviewPane;

    // GPU backend.
    private IComObject<ID3D11Device>? _device;
    private IComObject<ID3D11DeviceContext>? _context;
    private IComObject<ID3D11Texture2D>? _targetTexture;
    private IComObject<ID3D11Texture2D>? _staging;
    private bool _gpuUnavailable;

    // CPU fallback backend.
    private IComObject<IWICBitmap>? _targetWic;

    private IComObject<ID2D1RenderTarget>? _rt;
    private IComObject<ID2D1SolidColorBrush>? _brush;
    private IComObject<ID2D1Bitmap>? _srcBitmap;
    private IComObject<ID2D1Bitmap>? _mediaBitmap;
    private int _srcWidth;
    private int _srcHeight;
    private int _mediaWidth;
    private int _mediaHeight;
    private bool _hasMedia;

    /// <summary>"GPU (Direct3D 11)", "CPU (software)", or "none" before the first frame.</summary>
    public string BackendName { get; private set; } = "none";

    public bool HasOutput => _hasOutput;

    /// <summary>False until a camera frame has been uploaded (and again after a GPU device reset).</summary>
    public bool HasCameraFrame => _srcBitmap is not null;

    /// <summary>False when no media frame is loaded (none yet, cleared, or lost in a GPU device reset).</summary>
    public bool HasMediaFrame => _hasMedia && _mediaBitmap is not null;

    /// <summary>
    /// Size of the PREVIEW pane when it shows the raw camera wide shot: the
    /// camera's own aspect ratio, fitted inside <see cref="PaneWidth"/> x <see cref="PaneHeight"/>.
    /// </summary>
    public static (int Width, int Height) RawPreviewSize(int cameraWidth, int cameraHeight)
    {
        if (cameraWidth <= 0 || cameraHeight <= 0)
            return (PaneWidth, PaneHeight);
        double scale = Math.Min((double)PaneWidth / cameraWidth, (double)PaneHeight / cameraHeight);
        int w = Math.Clamp((int)Math.Round(cameraWidth * scale), 2, PaneWidth);
        int h = Math.Clamp((int)Math.Round(cameraHeight * scale), 2, PaneHeight);
        return (w, h);
    }

    // ---------- device ----------

    private void EnsureTarget()
    {
        if (_rt is not null)
            return;

        using var factory = D2D1Functions.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_MULTI_THREADED);
        var props = new D2D1_RENDER_TARGET_PROPERTIES
        {
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM
            },
            // Pin 1 DIP = 1 pixel regardless of the PC's display scaling.
            dpiX = 96,
            dpiY = 96,
        };

        if (!_gpuUnavailable)
        {
            try
            {
                CreateGpuTarget(factory, props);
                BackendName = "GPU (Direct3D 11)";
            }
            catch (Exception ex)
            {
                // No usable GPU (remote desktop, broken driver): fall back to the
                // CPU rasterizer rather than showing nothing.
                ReleaseDevice();
                _gpuUnavailable = true;
                AppLog.Warn($"GPU compositing unavailable, using CPU rendering: {ex.Message}");
            }
        }

        if (_rt is null)
        {
            _targetWic = WICImagingFactory.CreateBitmap(AtlasWidth, AtlasHeight,
                WICConstants.GUID_WICPixelFormat32bppPBGRA, WICBitmapCreateCacheOption.WICBitmapCacheOnDemand);
            _rt = factory.CreateWicBitmapRenderTarget(_targetWic, props);
            BackendName = "CPU (software)";
        }

        _brush = _rt.CreateSolidColorBrush(new _D3DCOLORVALUE(1, 0, 0, 0));
    }

    private void CreateGpuTarget(IComObject<ID2D1Factory> factory, D2D1_RENDER_TARGET_PROPERTIES props)
    {
        _device = D3D11Functions.D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
            D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, out var context);
        _context = context;

        _targetTexture = _device.CreateTexture2D(new D3D11_TEXTURE2D_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            Width = AtlasWidth,
            Height = AtlasHeight,
            ArraySize = 1,
            MipLevels = 1,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
        });
        _staging = _device.CreateTexture2D(new D3D11_TEXTURE2D_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            Width = AtlasWidth,
            Height = AtlasHeight,
            ArraySize = 1,
            MipLevels = 1,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        });

        var surface = new ComObject<IDXGISurface>((IDXGISurface)_targetTexture.Object, false);
        _rt = factory.CreateDxgiSurfaceRenderTarget(surface, props);
    }

    /// <summary>
    /// Drops every device-bound resource (render target, uploaded frames). Used
    /// when the GPU device is lost (driver update/reset): the next Render
    /// recreates it, and HasCameraFrame/HasMediaFrame going false tells the
    /// caller to upload fresh frames.
    /// </summary>
    private void ReleaseDevice()
    {
        _srcBitmap?.Dispose();
        _srcBitmap = null;
        _srcWidth = _srcHeight = 0;
        _mediaBitmap?.Dispose();
        _mediaBitmap = null;
        _mediaWidth = _mediaHeight = 0;
        _brush?.Dispose();
        _brush = null;
        _rt?.Dispose();
        _rt = null;
        _targetWic?.Dispose();
        _targetWic = null;
        _staging?.Dispose();
        _staging = null;
        _targetTexture?.Dispose();
        _targetTexture = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
    }

    private IComObject<ID2D1Bitmap> EnsureBitmap(ref IComObject<ID2D1Bitmap>? bitmap, ref int bmpWidth, ref int bmpHeight, int width, int height)
    {
        if (bitmap is null || bmpWidth != width || bmpHeight != height)
        {
            bitmap?.Dispose();
            var props = new D2D1_BITMAP_PROPERTIES
            {
                pixelFormat = new D2D1_PIXEL_FORMAT
                {
                    format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_IGNORE
                }
            };
            bitmap = _rt!.CreateBitmap<ID2D1Bitmap>(new D2D_SIZE_U((uint)width, (uint)height), 0, 0, props);
            bmpWidth = width;
            bmpHeight = height;
        }
        return bitmap;
    }

    // ---------- inputs ----------

    public unsafe void SetCameraFrame(byte[] data, int width, int height)
    {
        fixed (byte* p = data)
            SetCameraFrame((nint)p, width, height, width * 4);
    }

    /// <summary>Uploads a BGRA camera frame. <paramref name="data"/> only needs to stay valid for the call.</summary>
    public void SetCameraFrame(IntPtr data, int width, int height, int stride)
    {
        EnsureTarget();
        var bmp = EnsureBitmap(ref _srcBitmap, ref _srcWidth, ref _srcHeight, width, height);
        bmp.Object.CopyFromMemory(0, data, (uint)stride).ThrowOnError();
    }

    public unsafe void SetMediaFrame(byte[] data, int width, int height)
    {
        fixed (byte* p = data)
            SetMediaFrame((nint)p, width, height, width * 4);
    }

    /// <summary>Uploads a BGRA media frame. <paramref name="data"/> only needs to stay valid for the call.</summary>
    public void SetMediaFrame(IntPtr data, int width, int height, int stride)
    {
        EnsureTarget();
        var bmp = EnsureBitmap(ref _mediaBitmap, ref _mediaWidth, ref _mediaHeight, width, height);
        bmp.Object.CopyFromMemory(0, data, (uint)stride).ThrowOnError();
        _hasMedia = true;
    }

    /// <summary>Marks media as unavailable (capture stopped/stale); scenes fall back to a placeholder.</summary>
    public void ClearMedia() => _hasMedia = false;

    // ---------- rendering ----------

    /// <summary>Renders only the full-size program frame (kept for the DeviceCheck tests).</summary>
    public void RenderProgram(Scene program, SceneTransition? transition) =>
        Render(program, transition, RenderOutputs.Program, null);

    /// <summary>
    /// One compose tick's drawing. <paramref name="previewScene"/> null means
    /// the PREVIEW pane shows the raw camera wide shot (Camera preview);
    /// otherwise it shows that rendered scene (Media / OTS preview).
    /// </summary>
    public unsafe void Render(Scene program, SceneTransition? transition, RenderOutputs outputs, Scene? previewScene)
    {
        if (outputs == RenderOutputs.None)
            return;
        EnsureTarget();
        if (_srcBitmap is null)
            return;

        int rawW = 0, rawH = 0;
        if ((outputs & RenderOutputs.PreviewPane) != 0 && previewScene is null)
            (rawW, rawH) = RawPreviewSize(_srcWidth, _srcHeight);

        var rt = _rt!;
        rt.BeginDraw();
        if ((outputs & RenderOutputs.Program) != 0)
            DrawProgram(program, transition, new Region(0, 0, 1f));
        if ((outputs & RenderOutputs.ProgramPane) != 0)
            DrawProgram(program, transition, new Region(ProgramPaneLeft, PaneTop, 0.5f));
        if ((outputs & RenderOutputs.PreviewPane) != 0)
        {
            if (previewScene is { } scene)
            {
                DrawProgram(scene, null, new Region(PreviewPaneLeft, PaneTop, 0.5f));
            }
            else
            {
                // Raw camera, its own aspect ratio, top-left of the pane slot.
                var dest = new D2D_RECT_F(PreviewPaneLeft, PaneTop, PreviewPaneLeft + rawW, PaneTop + rawH);
                rt.Object.DrawBitmap(_srcBitmap.Object, (nint)(&dest), 1f,
                    D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, 0);
            }
        }

        var hr = rt.Object.EndDraw(0, 0);
        if (hr.IsError)
        {
            // Typically D2DERR_RECREATE_TARGET after a GPU reset / driver update.
            AppLog.Warn($"Compositor EndDraw failed (0x{(uint)hr.Value:X8}); recreating the render device.");
            ReleaseDevice();
            return;
        }

        Readback(outputs, rawW, rawH, previewScene is null);
    }

    /// <summary>Maps the 1920x1080 composition space onto part of the atlas.</summary>
    private readonly record struct Region(float X, float Y, float Scale)
    {
        public D2D_RECT_F Bounds => new(X, Y, X + OutWidth * Scale, Y + OutHeight * Scale);

        public D2D_RECT_F Map(float left, float top, float right, float bottom) =>
            new(X + left * Scale, Y + top * Scale, X + right * Scale, Y + bottom * Scale);
    }

    private void DrawProgram(Scene scene, SceneTransition? transition, Region region)
    {
        var rt = _rt!.Object;
        var bounds = region.Bounds;
        // Clip so a frame shifted for the OTS inset can't spill into a neighboring region.
        rt.PushAxisAlignedClip(ref bounds, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
        try
        {
            FillRect(bounds, BackgroundColor, 1f);
            DrawScene(scene, 1f, region);
            if (transition is not null)
                DrawScene(transition.To, (float)transition.EasedProgress, region);
        }
        finally
        {
            rt.PopAxisAlignedClip();
        }
    }

    private void FillRect(D2D_RECT_F rect, (float R, float G, float B) color, float opacity)
    {
        var brush = _brush!.Object;
        var c = new _D3DCOLORVALUE(1, color.R, color.G, color.B);
        brush.SetColor(ref c);
        brush.SetOpacity(opacity);
        _rt!.Object.FillRectangle(ref rect, brush);
    }

    private void DrawScene(Scene scene, float opacity, Region region)
    {
        if (opacity <= 0)
            return;

        switch (scene.Kind)
        {
            case SceneKind.Camera:
                DrawCameraCrop(scene.Ptz, opacity, region.Map(0, 0, OutWidth, OutHeight));
                break;

            case SceneKind.Media:
                DrawMedia(region.Map(0, 0, OutWidth, OutHeight), opacity);
                break;

            case SceneKind.OverShoulder:
            {
                // Camera behind, captured media boxed in the top-right corner.
                var (cameraPtz, destDx) = ShiftCameraForInset ? ShiftForInset(scene.Ptz) : (scene.Ptz, 0f);
                DrawCameraCrop(cameraPtz, opacity, region.Map(destDx, 0, destDx + OutWidth, OutHeight));
                float w = (float)(OutWidth * InsetWidthFraction);
                float h = w * 9f / 16f;
                float x = (float)(OutWidth - w - InsetMarginRight);
                float y = (float)InsetMarginTop;
                var insetRect = region.Map(x, y, x + w, y + h);
                DrawMedia(insetRect, opacity);
                if (BorderEnabled)
                    DrawInsetBorder(insetRect, opacity, InsetBorderThicknessPx * region.Scale);
                break;
            }
        }
    }

    /// <summary>
    /// Computes a left-shifted framing for OVER-THE-SHOULDER: pans the crop
    /// within the source frame by as much of the desired shift as the current
    /// zoom leaves room for (no-op at zoom 1, where the crop already spans the
    /// full source width), and returns a destination x-offset to cover the rest
    /// by sliding the whole rendered frame left, revealing the black background
    /// on the right edge.
    /// </summary>
    private (PtzState Ptz, float DestDx) ShiftForInset(PtzState ptz)
    {
        if (_srcWidth <= 0)
            return (ptz, 0f);

        var (cropX0, _, cropW, _) = ptz.CropRect(_srcWidth, _srcHeight);
        if (cropW <= 0)
            return (ptz, 0f);

        double desiredScreenShift = OutWidth * InsetShiftFraction;
        double desiredSourceShift = desiredScreenShift * (cropW / OutWidth);
        var shifted = ptz with { CenterX = ptz.CenterX + desiredSourceShift / _srcWidth };

        var (shiftedCropX, _, _, _) = shifted.CropRect(_srcWidth, _srcHeight);
        double achievedScreenShift = (shiftedCropX - cropX0) * (OutWidth / cropW);
        double leftoverScreenShift = Math.Max(0, desiredScreenShift - achievedScreenShift);

        return (shifted, (float)-leftoverScreenShift);
    }

    private unsafe void DrawCameraCrop(PtzState state, float opacity, D2D_RECT_F dest)
    {
        if (_srcBitmap is null)
            return;
        var (x, y, w, h) = state.CropRect(_srcWidth, _srcHeight);
        var src = new D2D_RECT_F((float)x, (float)y, (float)(x + w), (float)(y + h));
        _rt!.Object.DrawBitmap(_srcBitmap.Object, (nint)(&dest), opacity,
            D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, (nint)(&src));
    }

    /// <summary>
    /// Draws the captured media into <paramref name="dest"/> with aspect-fill:
    /// the 16:9 center of the source covers the rectangle edge to edge,
    /// cropping overflow (window chrome, ultrawide side bars). JW Library
    /// media is 16:9, so the actual content survives intact.
    /// </summary>
    private unsafe void DrawMedia(D2D_RECT_F dest, float opacity)
    {
        if (!_hasMedia || _mediaBitmap is null || _mediaWidth <= 0 || _mediaHeight <= 0)
        {
            // No media feed: neutral dark panel so fades still look intentional.
            FillRect(dest, (0.16f, 0.17f, 0.19f), opacity);
            return;
        }

        double cropW = Math.Min(_mediaWidth, _mediaHeight * 16.0 / 9.0);
        double cropH = cropW * 9.0 / 16.0;
        float sx = (float)((_mediaWidth - cropW) / 2);
        float sy = (float)((_mediaHeight - cropH) / 2);
        var src = new D2D_RECT_F(sx, sy, sx + (float)cropW, sy + (float)cropH);
        _rt!.Object.DrawBitmap(_mediaBitmap.Object, (nint)(&dest), opacity,
            D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, (nint)(&src));
    }

    /// <summary>Thin outline around the OTS media inset box, in <see cref="BorderColor"/>.</summary>
    private void DrawInsetBorder(D2D_RECT_F rect, float opacity, float thickness)
    {
        var brush = _brush!.Object;
        var c = new _D3DCOLORVALUE(1, BorderColor.R, BorderColor.G, BorderColor.B);
        brush.SetColor(ref c);
        brush.SetOpacity(opacity);
        // Inset the stroke rect by half the stroke width so the line hugs the media
        // edge rather than bleeding half its width outside the inset box.
        var half = thickness / 2f;
        var strokeRect = new D2D_RECT_F(rect.left + half, rect.top + half, rect.right - half, rect.bottom - half);
        _rt!.Object.DrawRectangle(ref strokeRect, brush, thickness, null);
    }

    // ---------- readback ----------

    private unsafe void Readback(RenderOutputs outputs, int rawW, int rawH, bool rawPreview)
    {
        bool wantProgram = (outputs & RenderOutputs.Program) != 0;
        bool wantPanes = (outputs & (RenderOutputs.ProgramPane | RenderOutputs.PreviewPane)) != 0;
        int top = wantProgram ? 0 : PaneTop;
        int bottom = wantPanes ? AtlasHeight : OutHeight;

        if (_targetTexture is not null)
        {
            // GPU: copy just the rows we need into the CPU-readable staging texture.
            var box = new D3D11_BOX { left = 0, top = (uint)top, front = 0, right = AtlasWidth, bottom = (uint)bottom, back = 1 };
            _context!.Object.CopySubresourceRegion(_staging!.Object, 0, 0, (uint)top, 0, _targetTexture.Object, 0, (nint)(&box));
            D3D11_MAPPED_SUBRESOURCE mapped = default;
            var hr = _context.Object.Map(_staging.Object, 0, D3D11_MAP.D3D11_MAP_READ, 0, (nint)(&mapped));
            if (hr.IsError)
                return;
            try
            {
                CopyRegions(outputs, (byte*)mapped.pData, mapped.RowPitch, rawW, rawH, rawPreview);
            }
            finally
            {
                _context.Object.Unmap(_staging.Object, 0);
            }
        }
        else
        {
            using var locked = _targetWic!.Lock(WICBitmapLockFlags.WICBitmapLockRead);
            locked.Object.GetStride(out var stride).ThrowOnError();
            locked.Object.GetDataPointer(out _, out var ptr).ThrowOnError();
            CopyRegions(outputs, (byte*)ptr, stride, rawW, rawH, rawPreview);
        }
    }

    private unsafe void CopyRegions(RenderOutputs outputs, byte* atlas, uint pitch, int rawW, int rawH, bool rawPreview)
    {
        lock (_outputLock)
        {
            if ((outputs & RenderOutputs.Program) != 0)
            {
                CopyRect(atlas, pitch, 0, 0, OutWidth, OutHeight, _output);
                _hasOutput = true;
            }
            if ((outputs & RenderOutputs.ProgramPane) != 0)
            {
                CopyRect(atlas, pitch, ProgramPaneLeft, PaneTop, PaneWidth, PaneHeight, _programPane);
                _hasProgramPane = true;
            }
            if ((outputs & RenderOutputs.PreviewPane) != 0)
            {
                int w = rawPreview ? rawW : PaneWidth;
                int h = rawPreview ? rawH : PaneHeight;
                CopyRect(atlas, pitch, PreviewPaneLeft, PaneTop, w, h, _previewPane);
                _previewPaneWidth = w;
                _previewPaneHeight = h;
                _previewPaneRaw = rawPreview;
                _hasPreviewPane = true;
            }
        }
    }

    private static unsafe void CopyRect(byte* atlas, uint pitch, int x, int y, int w, int h, byte[] dest)
    {
        int rowBytes = w * 4;
        fixed (byte* pDest = dest)
        {
            for (var row = 0; row < h; row++)
            {
                byte* src = atlas + (long)(y + row) * pitch + x * 4;
                Buffer.MemoryCopy(src, pDest + (long)row * rowBytes, dest.LongLength - (long)row * rowBytes, rowBytes);
            }
        }
    }

    // ---------- output ----------

    /// <summary>Copies the latest program frame (BGRA 1920x1080, tightly packed) to <paramref name="dest"/>.</summary>
    public bool CopyOutputTo(IntPtr dest, int destSize)
    {
        lock (_outputLock)
        {
            if (!_hasOutput || destSize < OutBytes)
                return false;
            Marshal.Copy(_output, 0, dest, OutBytes);
            return true;
        }
    }

    /// <summary>Copies the latest PROGRAM pane frame (BGRA <see cref="PaneWidth"/>x<see cref="PaneHeight"/>).</summary>
    public bool CopyProgramPaneTo(IntPtr dest, int width, int height, int stride)
    {
        lock (_outputLock)
        {
            if (!_hasProgramPane || width != PaneWidth || height != PaneHeight)
                return false;
            CopyOut(_programPane, PaneWidth, PaneHeight, dest, stride);
            return true;
        }
    }

    /// <summary>
    /// Copies the latest PREVIEW pane frame. Returns false if the pane's current
    /// size differs from <paramref name="width"/>x<paramref name="height"/> (the
    /// caller then resizes its bitmap from <see cref="PreviewPaneSize"/>).
    /// </summary>
    public bool CopyPreviewPaneTo(IntPtr dest, int width, int height, int stride, bool raw)
    {
        lock (_outputLock)
        {
            // A mode mismatch happens for one frame right after switching the
            // preview between Camera (raw) and Media/OTS (scene) — skip it.
            if (!_hasPreviewPane || raw != _previewPaneRaw || width != _previewPaneWidth || height != _previewPaneHeight)
                return false;
            CopyOut(_previewPane, width, height, dest, stride);
            return true;
        }
    }

    private static unsafe void CopyOut(byte[] source, int width, int height, IntPtr dest, int stride)
    {
        int rowBytes = width * 4;
        if (stride == rowBytes)
        {
            Marshal.Copy(source, 0, dest, rowBytes * height);
            return;
        }
        for (var y = 0; y < height; y++)
            Marshal.Copy(source, y * rowBytes, dest + y * stride, rowBytes);
    }

    public void Dispose() => ReleaseDevice();
}
