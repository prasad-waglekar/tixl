#nullable enable

using T3.Graphics.Compat;
using System.IO;
using StbImageWriteSharp;
using T3.Core.DataTypes;
using T3.Core.Resource;
using Format = T3.Graphics.Format;

namespace T3.Editor.Gui.Windows.RenderExport;

internal static class ScreenshotWriter
{
    internal enum FileFormats
    {
        Png,
        Jpg,
        Exr,
    }

    private static TextureBgraReadAccess? _textureBgraReadAccess;
    internal static string? LastFilename { get; private set; }

    // EXR needs the source pixels unchanged, so it bypasses the 8-bit BGRA conversion.
    private static TextureReadAccess? _floatReadAccess;
    private static int _lastUpdateFrame = 0;

    internal static void ClearQueue()
    {
        _textureBgraReadAccess?.ClearQueue();
        _floatReadAccess?.ClearQueue();
    }

    internal static void Update()
    {
        // Once per UI frame. Counted in UI frames rather than playback frames, which stand still while no
        // project is focused and would hold a capture of the editor's own window forever.
        var frame = ImGuiNET.ImGui.GetFrameCount();
        if (frame == _lastUpdateFrame)
            return;

        _textureBgraReadAccess?.Update();
        _floatReadAccess?.Update();
        _lastUpdateFrame = frame;
    }

    internal static bool InitiateConvertAndReadBack2(T3.Core.DataTypes.Texture2D gpuTexture, TextureBgraReadAccess.OnReadComplete saveSampleAfterReadback)
    {
        if (_textureBgraReadAccess == null)
            _textureBgraReadAccess = new TextureBgraReadAccess();
        
        return _textureBgraReadAccess.InitiateConvertAndReadBack(gpuTexture, saveSampleAfterReadback);        
    }

    /// <param name="onComplete">Receives the written path, or null if the readback or the file write failed.</param>
    /// <param name="opaque">Write alpha as fully opaque — for a UI back-buffer capture, whose alpha is
    /// render residue that makes the PNG see-through in viewers.</param>
    internal static bool StartSavingToFile(T3.Core.DataTypes.Texture2D gpuTexture, string filepath, FileFormats format, Action<string?>? onComplete = null, bool logErrors=true, bool opaque = false)
    {
        if (format == FileFormats.Exr)
            return StartSavingExr(gpuTexture, filepath, onComplete, logErrors, opaque);

        _textureBgraReadAccess ??= new TextureBgraReadAccess();
        // Format and opacity travel with each request: several saves can be in flight at once.
        return _textureBgraReadAccess.InitiateConvertAndReadBack(gpuTexture, request => 
                                                                             {
                                                                                 var saved = TryWriteFile(request, filepath, format, opaque, logErrors);
                                                                                 onComplete?.Invoke(saved ? filepath : null);
                                                                             }, filepath);        
    }
    
    
    private static bool StartSavingExr(T3.Core.DataTypes.Texture2D gpuTexture, string filepath, Action<string?>? onComplete,
                                       bool logErrors, bool opaque)
    {
        if (gpuTexture == null! || gpuTexture.IsDisposed)
            return false;

        var textureFormat = gpuTexture.Description.Format;
        if (textureFormat is not (Format.R16G16B16A16_Float or Format.R32G32B32A32_Float))
        {
            if (logErrors)
                Log.Warning($"EXR export needs an R16G16B16A16_Float or R32G32B32A32_Float texture, but got {textureFormat}");

            return false;
        }

        _floatReadAccess ??= new TextureReadAccess();
        return _floatReadAccess.InitiateReadAndConvert(gpuTexture, request =>
                                                                   {
                                                                       var saved = TryWriteExr(request, filepath, opaque, logErrors);
                                                                       onComplete?.Invoke(saved ? filepath : null);
                                                                   }, filepath);
    }

    private static bool TryWriteExr(TextureReadAccess.ReadRequestItem request, string filepath, bool opaque, bool logErrors)
    {
        try
        {
            if (request.CpuAccessTexture.IsDisposed || request.DataPointer == IntPtr.Zero)
            {
                if (logErrors)
                    Log.Warning("EXR export: texture readback failed for " + filepath);

                return false;
            }

            var description = request.CpuAccessTexture.Description;
            var width = description.Width;
            var height = description.Height;
            var isHalf = description.Format == Format.R16G16B16A16_Float;

            var valuesPerRow = width * 4;
            var rgba = new float[valuesPerRow * height];
            var halfRow = isHalf ? new short[valuesPerRow] : null;

            // Rows are copied one by one because the row pitch can include padding.
            for (var y = 0; y < height; y++)
            {
                var source = request.DataPointer + y * request.RowPitch;
                var target = y * valuesPerRow;

                if (halfRow == null)
                {
                    System.Runtime.InteropServices.Marshal.Copy(source, rgba, target, valuesPerRow);
                    continue;
                }

                System.Runtime.InteropServices.Marshal.Copy(source, halfRow, 0, valuesPerRow);
                for (var x = 0; x < valuesPerRow; x++)
                {
                    rgba[target + x] = (float)BitConverter.Int16BitsToHalf(halfRow[x]);
                }
            }

            if (opaque)
            {
                for (var i = 3; i < rgba.Length; i += 4)
                {
                    rgba[i] = 1f;
                }
            }

            // FP16 sources are stored as half, which is lossless for them and gives smaller files.
            var result = TinyEXR.Exr.SaveEXR(rgba, width, height, 4, isHalf, filepath);
            if (result != TinyEXR.ResultCode.Success)
            {
                if (logErrors)
                    Log.Warning($"Failed to export EXR ({result}): {filepath}");

                return false;
            }

            LastFilename = filepath;
            return true;
        }
        catch (Exception e)
        {
            if (logErrors)
                Log.Warning("Failed to export EXR: " + e.Message);

            return false;
        }
    }

    private static bool TryWriteFile(TextureBgraReadAccess.ReadRequestItem request, string filepath, FileFormats format, bool opaque, bool logErrors)
    {
        var immediateContext = ResourceManager.Device.ImmediateContext;
        if (request.CpuAccessTexture.IsDisposed)
        {
            if(logErrors)
                Log.Debug("ScreenshotWriter: Texture was disposed before readback was complete");
            return false;
        }
        
        var dataBox = immediateContext.MapSubresource(request.CpuAccessTexture,
                                                      0,
                                                      0,
                                                      T3.Graphics.Compat.MapMode.Read,
                                                      T3.Graphics.Compat.MapFlags.None,
                                                      out var imageStream);
        using var dataStream = imageStream;

        var width = request.CpuAccessTexture.Description.Width;
        var height = request.CpuAccessTexture.Description.Height;

        // Rows are copied out one by one: the mapped row pitch is padded and can exceed width * 4. JPEG has no
        // alpha, so it gets three bytes per pixel.
        var isPng = format == FileFormats.Png;
        var bytesPerPixel = isPng ? 4 : 3;
        var pixels = new byte[width * height * bytesPerPixel];
        var row = new byte[width * 4];

        try
        {
            for (var y = 0; y < height; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(dataBox.DataPointer + y * dataBox.RowPitch, row, 0, row.Length);
                var target = y * width * bytesPerPixel;
                for (var x = 0; x < width; x++)
                {
                    // The readback converts to BGRA, and a PNG wants RGB.
                    var source = x * 4;
                    pixels[target++] = row[source + 2];
                    pixels[target++] = row[source + 1];
                    pixels[target++] = row[source];
                    if (isPng)
                        pixels[target++] = opaque ? (byte)255 : row[source + 3];
                }
            }

            using var file = File.Create(filepath);
            var writer = new ImageWriter();
            if (isPng)
            {
                writer.WritePng(pixels, width, height, ColorComponents.RedGreenBlueAlpha, file);
            }
            else
            {
                writer.WriteJpg(pixels, width, height, ColorComponents.RedGreenBlue, file, JpegQuality);
            }

            LastFilename = filepath;
            return true;
        }
        catch (Exception e)
        {
            if (logErrors)
                Log.Warning("Failed to export image: " + e.Message);

            return false;
        }
    }

    private const int JpegQuality = 90;



}