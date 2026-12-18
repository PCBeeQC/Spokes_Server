using System;
using System.IO;
using System.Threading;
using SkiaSharp;

namespace Spokes_Server.Core.Services.Content;

public sealed record ProcessedUploadImage(
    Stream ProcessedStream,
    int? Width,
    int? Height,
    byte[]? ThumbnailBytes,
    byte[]? SmallThumbnailBytes = null);
public sealed record OptimizedImageResult(byte[] Bytes, string MimeType);

public class ImageProcessingService
{
    public const int StandardThumbMaxDim = 1280;
    public const int StandardThumbQuality = 82;
    public const int SmallThumbMaxDim = 400;
    public const int SmallThumbQuality = 82;
    public const int MaxImageDimension = 16384;
    public const long MaxImagePixels = 100_000_000;
    public const long MaxInputBytes = 50 * 1024 * 1024;

    // Bounds concurrent SkiaSharp native image decodes to prevent multi-request memory spikes
    private static readonly SemaphoreSlim NativeDecodeSemaphore = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

    private static bool AreDimensionsWithinCeiling(int width, int height) =>
        width > 0 && height > 0 &&
        width <= MaxImageDimension && height <= MaxImageDimension &&
        (long)width * height <= MaxImagePixels;

    private static SKBitmap? DecodeScaledAndOriented(SKCodec codec, int targetMaxDim)
    {
        var rawInfo = codec.Info;
        if (!AreDimensionsWithinCeiling(rawInfo.Width, rawInfo.Height))
        {
            return null;
        }

        var decodeInfo = new SKImageInfo(rawInfo.Width, rawInfo.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (targetMaxDim > 0 && (rawInfo.Width > targetMaxDim || rawInfo.Height > targetMaxDim))
        {
            var (fitW, fitH) = CalculateFitDimensions(rawInfo.Width, rawInfo.Height, targetMaxDim);
            var scaled = codec.GetScaledDimensions(Math.Min(1.0f, Math.Max((float)fitW / rawInfo.Width, (float)fitH / rawInfo.Height) * 1.25f));
            if (scaled.Width >= fitW && scaled.Height >= fitH && (scaled.Width < rawInfo.Width || scaled.Height < rawInfo.Height))
            {
                decodeInfo = new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            }
        }

        SKBitmap decoded = new(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            decoded.Dispose();
            decodeInfo = new SKImageInfo(rawInfo.Width, rawInfo.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            decoded = new SKBitmap(decodeInfo);
            result = codec.GetPixels(decodeInfo, decoded.GetPixels());
            if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
            {
                decoded.Dispose();
                return null;
            }
        }

        if (codec.EncodedOrigin is not (SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default))
        {
            var oriented = AutoOrientBitmap(decoded, codec.EncodedOrigin);
            if (!ReferenceEquals(oriented, decoded))
            {
                decoded.Dispose();
                decoded = oriented;
            }
        }

        if (targetMaxDim > 0)
        {
            var (fitW, fitH) = CalculateFitDimensions(decoded.Width, decoded.Height, targetMaxDim);
            if (fitW != decoded.Width || fitH != decoded.Height)
            {
                var resized = decoded.Resize(new SKImageInfo(fitW, fitH), new SKSamplingOptions(new SKCubicResampler(1 / 3.0f, 1 / 3.0f)));
                if (resized != null)
                {
                    decoded.Dispose();
                    decoded = resized;
                }
            }
        }

        return decoded;
    }

    public bool TryGenerateThumbnail(
        Stream inputStream,
        out Stream? thumbnailData,
        int maxDim = StandardThumbMaxDim,
        int quality = StandardThumbQuality)
    {
        thumbnailData = null;
        if (inputStream == null || !inputStream.CanRead)
        {
            return false;
        }

        if (inputStream.CanSeek && inputStream.Length > MaxInputBytes)
        {
            return false;
        }

        NativeDecodeSemaphore.Wait();
        try
        {
            using var skStream = new SKManagedStream(inputStream, disposeManagedStream: false);
            using var codec = SKCodec.Create(skStream);
            if (codec == null || !AreDimensionsWithinCeiling(codec.Info.Width, codec.Info.Height))
            {
                return false;
            }

            using var thumbBitmap = DecodeScaledAndOriented(codec, maxDim);
            if (thumbBitmap == null) return false;

            var ms = new MemoryStream();
            using var encoded = thumbBitmap.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100));
            if (encoded == null)
            {
                ms.Dispose();
                return false;
            }
            encoded.SaveTo(ms);
            ms.Position = 0;
            thumbnailData = ms;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            NativeDecodeSemaphore.Release();
        }
    }

    public OptimizedImageResult OptimizeImage(byte[] inputBytes, int maxDimension)
    {
        if (inputBytes == null || inputBytes.Length == 0 || inputBytes.Length > MaxInputBytes)
        {
            return new OptimizedImageResult(inputBytes ?? [], "image/png");
        }

        NativeDecodeSemaphore.Wait();
        try
        {
            using var inputStream = new MemoryStream(inputBytes, writable: false);
            using var skStream = new SKManagedStream(inputStream, disposeManagedStream: false);
            using var codec = SKCodec.Create(skStream);
            if (codec == null || !AreDimensionsWithinCeiling(codec.Info.Width, codec.Info.Height))
            {
                return new OptimizedImageResult(inputBytes, "image/png");
            }

            using var workingBitmap = DecodeScaledAndOriented(codec, maxDimension);
            if (workingBitmap == null)
            {
                return new OptimizedImageResult(inputBytes, "image/png");
            }

            bool isJpeg = inputBytes is [0xFF, 0xD8, ..];
            SKEncodedImageFormat format = isJpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png;
            int quality = isJpeg ? 85 : 100;
            string mimeType = isJpeg ? "image/jpeg" : "image/png";

            using var image = SKImage.FromBitmap(workingBitmap);
            using var data = image.Encode(format, quality);
            var resultBytes = data.ToArray();

            return new OptimizedImageResult(resultBytes, mimeType);
        }
        catch
        {
            return new OptimizedImageResult(inputBytes, "image/png");
        }
        finally
        {
            NativeDecodeSemaphore.Release();
        }
    }

    public bool TryProcessUploadImage(
        Stream inputStream,
        string contentType,
        long fileLength,
        out ProcessedUploadImage result,
        int maxMainDim = 3840,
        int quality = 90)
    {
        result = new ProcessedUploadImage(inputStream, null, null, null);

        if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Mitigate memory exhaustion from huge "image bombs"
        if (fileLength > MaxInputBytes)
        {
            return false;
        }

        NativeDecodeSemaphore.Wait();
        try
        {
            using var skStream = new SKManagedStream(inputStream, disposeManagedStream: false);
            using var codec = SKCodec.Create(skStream);
            if (codec == null)
            {
                if (inputStream.CanSeek) inputStream.Position = 0;
                return false;
            }

            int rawWidth = codec.Info.Width;
            int rawHeight = codec.Info.Height;

            if (!AreDimensionsWithinCeiling(rawWidth, rawHeight))
            {
                if (inputStream.CanSeek) inputStream.Position = 0;
                return false;
            }

            bool needsOrientation = codec.EncodedOrigin != SKEncodedOrigin.TopLeft &&
                                    codec.EncodedOrigin != SKEncodedOrigin.Default;
            bool isRotated90 = codec.EncodedOrigin is SKEncodedOrigin.LeftTop
                or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom
                or SKEncodedOrigin.LeftBottom;
            int orientedRawWidth = isRotated90 ? rawHeight : rawWidth;
            int orientedRawHeight = isRotated90 ? rawWidth : rawHeight;

            bool needsMainDownscale = maxMainDim > 0 && (orientedRawWidth > maxMainDim || orientedRawHeight > maxMainDim);
            bool modifiedMainImage = needsOrientation || needsMainDownscale;

            // Decode at the smallest dimension required:
            // - If the original stream is kept unmodified (pass-through), decode directly at StandardThumbMaxDim!
            // - If re-encoding the main image, decode directly at maxMainDim via SKCodec.GetScaledDimensions.
            int decodeTargetDim = modifiedMainImage
                ? (maxMainDim > 0 ? maxMainDim : 0)
                : StandardThumbMaxDim;

            using var workingBitmap = DecodeScaledAndOriented(codec, decodeTargetDim);
            if (workingBitmap == null)
            {
                if (inputStream.CanSeek) inputStream.Position = 0;
                return false;
            }

            Stream processedStream = inputStream;
            int finalWidth;
            int finalHeight;
            if (modifiedMainImage)
            {
                var ms = new MemoryStream();
                var format = contentType.Contains("png", StringComparison.OrdinalIgnoreCase) ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
                int encodeQuality = Math.Clamp(quality, 1, 100);
                workingBitmap.Encode(ms, format, encodeQuality);
                ms.Position = 0;
                processedStream = ms;
                finalWidth = workingBitmap.Width;
                finalHeight = workingBitmap.Height;
            }
            else
            {
                finalWidth = orientedRawWidth;
                finalHeight = orientedRawHeight;
                if (inputStream.CanSeek) inputStream.Position = 0;
            }

            // GENERATE STANDARD (1280px q82) & SMALL GRID (400px q82) THUMBNAILS IN ONE PASS
            var (thumbWidth, thumbHeight) = CalculateFitDimensions(workingBitmap.Width, workingBitmap.Height, StandardThumbMaxDim);

            bool didResize = false;
            SKBitmap thumbBitmap = workingBitmap;
            if (thumbWidth != workingBitmap.Width || thumbHeight != workingBitmap.Height)
            {
                var resizedThumb = workingBitmap.Resize(new SKImageInfo(thumbWidth, thumbHeight), new SKSamplingOptions(new SKCubicResampler(1 / 3.0f, 1 / 3.0f)));
                if (resizedThumb != null)
                {
                    thumbBitmap = resizedThumb;
                    didResize = true;
                }
            }

            byte[]? thumbBytes = null;
            byte[]? smallThumbBytes = null;
            try
            {
                using var thumbData = thumbBitmap.Encode(SKEncodedImageFormat.Jpeg, StandardThumbQuality);
                thumbBytes = thumbData?.ToArray();

                var (smWidth, smHeight) = CalculateFitDimensions(thumbBitmap.Width, thumbBitmap.Height, SmallThumbMaxDim);
                if (smWidth != thumbBitmap.Width || smHeight != thumbBitmap.Height)
                {
                    using var smallBitmap = thumbBitmap.Resize(new SKImageInfo(smWidth, smHeight), new SKSamplingOptions(new SKCubicResampler(1 / 3.0f, 1 / 3.0f)));
                    if (smallBitmap != null)
                    {
                        using var smallData = smallBitmap.Encode(SKEncodedImageFormat.Jpeg, SmallThumbQuality);
                        smallThumbBytes = smallData?.ToArray();
                    }
                }
                else
                {
                    using var smallData = thumbBitmap.Encode(SKEncodedImageFormat.Jpeg, SmallThumbQuality);
                    smallThumbBytes = smallData?.ToArray();
                }
            }
            finally
            {
                if (didResize && !ReferenceEquals(thumbBitmap, workingBitmap))
                {
                    thumbBitmap.Dispose();
                }
            }

            result = new ProcessedUploadImage(processedStream, finalWidth, finalHeight, thumbBytes, smallThumbBytes);
            return true;
        }
        catch
        {
            if (inputStream.CanSeek) inputStream.Position = 0;
            return false;
        }
        finally
        {
            NativeDecodeSemaphore.Release();
        }
    }

    public static SKBitmap AutoOrientBitmap(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        var isRotated = origin == SKEncodedOrigin.LeftTop ||
                        origin == SKEncodedOrigin.RightTop ||
                        origin == SKEncodedOrigin.RightBottom ||
                        origin == SKEncodedOrigin.LeftBottom;

        int newWidth = isRotated ? bitmap.Height : bitmap.Width;
        int newHeight = isRotated ? bitmap.Width : bitmap.Height;

        var oriented = new SKBitmap(newWidth, newHeight);
        using var canvas = new SKCanvas(oriented);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(bitmap.Width, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(bitmap.Width, bitmap.Height);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, bitmap.Height);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(bitmap.Height, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(bitmap.Height, bitmap.Width);
                canvas.RotateDegrees(270);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, bitmap.Width);
                canvas.RotateDegrees(270);
                break;
            default:
                return bitmap;
        }

        canvas.DrawBitmap(bitmap, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
        return oriented;
    }

    private static (int Width, int Height) CalculateFitDimensions(int srcWidth, int srcHeight, int maxDimension)
    {
        if (maxDimension <= 0 || (srcWidth <= maxDimension && srcHeight <= maxDimension))
        {
            return (srcWidth, srcHeight);
        }

        if (srcWidth > srcHeight)
        {
            return (maxDimension, Math.Max(1, (int)Math.Round((double)srcHeight * maxDimension / srcWidth)));
        }

        return (Math.Max(1, (int)Math.Round((double)srcWidth * maxDimension / srcHeight)), maxDimension);
    }
}
