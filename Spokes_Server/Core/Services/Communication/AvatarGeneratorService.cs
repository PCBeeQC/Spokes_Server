using System;
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Communication;

/// <summary>
/// Service that generates PNG avatars dynamically on the server using SkiaSharp.
/// NOTE: Dynamic server-side image generation is required because external consumers (such as native mobile clients,
/// email clients, and web push notification payloads) request user avatars via static image URLs (e.g. /spokesapi/Media/Avatar/{userId}).
/// Offloading this to client-side CSS/JS/SVG would break avatar display in push notifications, mobile apps, and emails.
/// </summary>
public class AvatarGeneratorService
{
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<AvatarGeneratorService>? _logger;
    private SKTypeface? _typeface;

    public AvatarGeneratorService(IWebHostEnvironment env, ILogger<AvatarGeneratorService>? logger = null)
    {
        _env = env;
        _logger = logger;
        LoadFont();
    }

    private void LoadFont()
    {
        try
        {
            string fontPath = Path.Combine(_env.WebRootPath, "fonts", "Roboto-Regular.ttf");
            if (File.Exists(fontPath))
            {
                _typeface = SKTypeface.FromFile(fontPath);
            }
        }
        catch (Exception ex)
        {
            // Fallback will use default typeface if Roboto fails to load
            _logger?.LogWarning(ex, "[AvatarGeneratorService] Failed to load Roboto font: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Safely validates and resolves an employee's uploaded avatar file path on disk without allowing
    /// path traversal. Shared by <c>MediaController</c> and <c>PublicMeetingController</c>.
    /// </summary>
    public static bool TryResolveSafeAvatarFilePath(
        Employee? employee,
        IFileService? fileService,
        out string? fullPath,
        out bool invalidFileName)
    {
        fullPath = null;
        invalidFileName = false;

        if (employee == null || fileService == null || string.IsNullOrEmpty(employee.AvatarFile))
        {
            return false;
        }

        var safeFileName = Path.GetFileName(employee.AvatarFile);
        if (!string.Equals(safeFileName, employee.AvatarFile, StringComparison.Ordinal) ||
            safeFileName.Contains("..", StringComparison.Ordinal) ||
            safeFileName.Contains('/') ||
            safeFileName.Contains('\\'))
        {
            invalidFileName = true;
            return false;
        }

        try
        {
            var path = fileService.GetAvatarPhysicalPath(employee.Id, safeFileName);
            if (File.Exists(path))
            {
                fullPath = Path.GetFullPath(path);
                return true;
            }
        }
        catch (ArgumentException)
        {
            invalidFileName = true;
        }

        return false;
    }

    /// <summary>
    /// Safely validates and resolves an uploaded bot/webhook avatar file path on disk without allowing path traversal.
    /// </summary>
    public static bool TryResolveSafeIntegrationAvatarFilePath(
        string? integrationSenderId,
        string? avatarFile,
        IFileService? fileService,
        out string? fullPath,
        out bool invalidFileName)
    {
        fullPath = null;
        invalidFileName = false;

        if (string.IsNullOrWhiteSpace(integrationSenderId) || fileService == null || string.IsNullOrEmpty(avatarFile))
        {
            return false;
        }

        var safeFileName = Path.GetFileName(avatarFile);
        if (!string.Equals(safeFileName, avatarFile, StringComparison.Ordinal) ||
            safeFileName.Contains("..", StringComparison.Ordinal) ||
            safeFileName.Contains('/') ||
            safeFileName.Contains('\\'))
        {
            invalidFileName = true;
            return false;
        }

        try
        {
            var path = fileService.GetIntegrationAvatarPhysicalPath(integrationSenderId, safeFileName);
            if (File.Exists(path))
            {
                fullPath = Path.GetFullPath(path);
                return true;
            }
        }
        catch (ArgumentException)
        {
            invalidFileName = true;
        }

        return false;
    }

    // Material Design Icons "smart_toy" (24x24 viewBox) — matches MudBlazor Icons.Material.Filled.SmartToy
    private const string SmartToySvgPathData =
        "M20 9V7c0-1.1-.9-2-2-2h-3c0-1.66-1.34-3-3-3S9 3.34 9 5H6c-1.1 0-2 .9-2 2v2c-1.66 0-3 1.34-3 3s1.34 3 3 3v4c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2v-4c1.66 0 3-1.34 3-3s-1.34-3-3-3z" +
        "M7.5 11.5c0-.83.67-1.5 1.5-1.5s1.5.67 1.5 1.5S9.83 13 9 13s-1.5-.67-1.5-1.5z" +
        "M16 17H8v-2h8v2z" +
        "m-1-4c-.83 0-1.5-.67-1.5-1.5S14.17 10 15 10s1.5.67 1.5 1.5S15.83 13 15 13z";

    /// <summary>
    /// Generates the uniform circular default bot/webhook avatar PNG (accent circle + centered white SmartToy glyph).
    /// Used by MediaController for WebPush, mobile push notifications, and in-app snackbars when no custom avatar is uploaded.
    /// </summary>
    public byte[] GenerateIntegrationAvatar(string? profileColor, string defaultColor = IntegrationIdentityHelper.DefaultBotColor)
    {
        const int size = 192;
        using var bitmap = new SKBitmap(size, size);
        using var canvas = new SKCanvas(bitmap);

        if (string.IsNullOrWhiteSpace(profileColor) || !SKColor.TryParse(profileColor, out var bgColor))
        {
            if (!SKColor.TryParse(defaultColor, out bgColor))
            {
                SKColor.TryParse(IntegrationIdentityHelper.DefaultBotColor, out bgColor);
            }
        }

        canvas.Clear(SKColors.Transparent);
        using var bgPaint = new SKPaint
        {
            Color = bgColor,
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        };
        canvas.DrawCircle(size / 2f, size / 2f, size / 2f, bgPaint);

        using var glyphPath = SKPath.ParseSvgPathData(SmartToySvgPathData);
        if (glyphPath != null)
        {
            glyphPath.FillType = SKPathFillType.EvenOdd;
            // Scale 24x24 Material glyph to ~54% of avatar diameter (matching MudAvatar + MudIcon visual weight)
            float iconSize = size * 0.54f;
            float scale = iconSize / 24f;
            float offset = (size - iconSize) / 2f;

            canvas.Save();
            canvas.Translate(offset, offset);
            canvas.Scale(scale, scale);

            using var glyphPaint = new SKPaint
            {
                Color = SKColors.White,
                IsAntialias = true,
                Style = SKPaintStyle.Fill
            };
            canvas.DrawPath(glyphPath, glyphPaint);
            canvas.Restore();
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public byte[] GenerateAvatar(string? firstName, string? lastName, string? profileColor)
    {
        int size = 192;
        using var bitmap = new SKBitmap(size, size);
        using var canvas = new SKCanvas(bitmap);

        // Parse color
        if (string.IsNullOrEmpty(profileColor) || !SKColor.TryParse(profileColor, out SKColor bgColor))
        {
            SKColor.TryParse("#673ab7", out bgColor); // Default MudBlazor DeepPurple
        }

        // Draw background circle
        canvas.Clear(SKColors.Transparent);
        using var bgPaint = new SKPaint
        {
            Color = bgColor,
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        };
        canvas.DrawCircle(size / 2f, size / 2f, size / 2f, bgPaint);

        string f = string.IsNullOrEmpty(firstName) ? "" : firstName[..1];
        string l = string.IsNullOrEmpty(lastName) ? "" : lastName[..1];
        string initials = $"{f}{l}".ToUpperInvariant();
        if (string.IsNullOrEmpty(initials))
        {
            initials = "?";
        }

        // Draw text
        using var font = new SKFont
        {
            Typeface = _typeface ?? SKTypeface.Default,
            Size = size * 0.45f
        };

        using var textPaint = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true
        };

        font.GetFontMetrics(out SKFontMetrics fontMetrics);
        float textHeight = fontMetrics.Descent - fontMetrics.Ascent;
        float textOffset = (textHeight / 2) - fontMetrics.Descent;

        float textWidth = font.MeasureText(initials);
        float x = (size / 2f) - (textWidth / 2f);
        float y = (size / 2f) + textOffset;

        canvas.DrawText(initials, x, y, SKTextAlign.Left, font, textPaint);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
