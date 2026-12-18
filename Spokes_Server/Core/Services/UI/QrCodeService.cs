using System;
using System.Text;
using QRCoder;

namespace Spokes_Server.Core.Services.UI;

/// <summary>
/// Pure-C# vector SVG QR code generator (zero native OS/GDI dependencies)
/// shared across Event Albums and other Spokes link-sharing surfaces.
/// </summary>
public sealed class QrCodeService
{
    /// <summary>
    /// Generates a self-contained SVG string for <paramref name="content"/> with a scannable quiet zone.
    /// Returns an empty string if <paramref name="content"/> is null or whitespace.
    /// </summary>
    public string GenerateSvg(string? content, int pixelsPerModule = 8, bool drawQuietZones = true)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var clampedPixels = Math.Clamp(pixelsPerModule, 2, 32);
        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(content.Trim(), QRCodeGenerator.ECCLevel.M);
        using var svgCode = new SvgQRCode(qrData);
        return svgCode.GetGraphic(
            clampedPixels,
            darkColorHex: "#111118",
            lightColorHex: "#ffffff",
            drawQuietZones: drawQuietZones,
            sizingMode: SvgQRCode.SizingMode.ViewBoxAttribute);
    }

    /// <summary>
    /// Generates a data URI (<c>data:image/svg+xml;base64,...</c>) suitable for <c>&lt;img src&gt;</c>,
    /// download links, and printable cards without injecting raw HTML/SVG markup.
    /// </summary>
    public string GenerateSvgDataUri(string? content, int pixelsPerModule = 8)
    {
        var svg = GenerateSvg(content, pixelsPerModule);
        if (string.IsNullOrEmpty(svg))
        {
            return string.Empty;
        }

        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }
}
