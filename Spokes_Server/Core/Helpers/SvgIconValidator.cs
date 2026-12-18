using System;
using System.Collections.Generic;
using System.Xml;
using System.Xml.Linq;
using Spokes_Server.Core.Services.UI;

namespace Spokes_Server.Core.Helpers;

/// <summary>
/// Validates SVG icon fragments rendered inside MudIcon or raw MarkupString SVG containers.
/// Permits either exact catalog icons from <see cref="MaterialIconCatalogService"/> or strictly
/// inert geometry-only SVG markup (zero scripts, event handlers, external references, or styles).
/// </summary>
public static class SvgIconValidator
{
    private const int MaxIconLength = 16_384;

    private static readonly HashSet<string> AllowedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "svg", "g", "path", "circle", "rect", "line", "polyline", "polygon", "ellipse"
    };

    private static readonly HashSet<string> AllowedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "d", "x", "y", "x1", "y1", "x2", "y2", "cx", "cy", "r", "rx", "ry",
        "width", "height", "points", "fill", "fill-opacity", "fill-rule", "clip-rule",
        "stroke", "stroke-width", "stroke-linecap", "stroke-linejoin", "stroke-opacity",
        "opacity", "transform", "viewBox", "xmlns", "enable-background"
    };

    public static bool IsValidIconSvg(string? svg, MaterialIconCatalogService? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(svg))
        {
            return false;
        }

        var trimmed = svg.Trim();
        if (trimmed.Length > MaxIconLength)
        {
            return false;
        }

        if (catalog != null && catalog.IsKnownCatalogSvg(trimmed))
        {
            return true;
        }

        if (MaterialIconCatalogService.IsKnownBuiltInSvg(trimmed))
        {
            return true;
        }

        return IsSafeGeometryOnlySvgFragment(trimmed);
    }

    public static string SanitizeOrDefault(string? svg, string defaultSvg, MaterialIconCatalogService? catalog = null) =>
        IsValidIconSvg(svg, catalog) ? svg!.Trim() : defaultSvg;

    public static string? SanitizeOrNull(string? svg, MaterialIconCatalogService? catalog = null) =>
        IsValidIconSvg(svg, catalog) ? svg!.Trim() : null;

    /// <summary>
    /// Validates that an SVG fragment parses cleanly as XML (with DTD/entity processing disabled)
    /// and contains exclusively static geometric vector primitives with safe attribute values.
    /// </summary>
    internal static bool IsSafeGeometryOnlySvgFragment(string fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment) || fragment.Length > MaxIconLength)
        {
            return false;
        }

        // Fast-reject obvious dangerous tokens regardless of XML structure
        if (fragment.Contains("<!", StringComparison.Ordinal) ||
            fragment.Contains("<?", StringComparison.Ordinal) ||
            fragment.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
            fragment.Contains("vbscript:", StringComparison.OrdinalIgnoreCase) ||
            fragment.Contains("data:", StringComparison.OrdinalIgnoreCase) ||
            fragment.Contains("expression(", StringComparison.OrdinalIgnoreCase) ||
            fragment.Contains("url(", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxIconLength + 64,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true
            };

            var wrapped = $"<root>{fragment}</root>";
            using var reader = XmlReader.Create(new System.IO.StringReader(wrapped), settings);
            var doc = XDocument.Load(reader, LoadOptions.None);
            if (doc.Root == null || !doc.Root.HasElements)
            {
                return false;
            }

            foreach (var node in doc.Root.DescendantNodes())
            {
                if (node is XText textNode)
                {
                    // Vector icon fragments must not contain arbitrary text payloads
                    if (!string.IsNullOrWhiteSpace(textNode.Value))
                    {
                        return false;
                    }
                    continue;
                }

                if (node is not XElement elem)
                {
                    return false;
                }

                if (!AllowedElements.Contains(elem.Name.LocalName))
                {
                    return false;
                }

                foreach (var attr in elem.Attributes())
                {
                    if (attr.IsNamespaceDeclaration)
                    {
                        if (!string.Equals(attr.Value, "http://www.w3.org/2000/svg", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                        continue;
                    }

                    var localName = attr.Name.LocalName;
                    if (!string.IsNullOrEmpty(attr.Name.NamespaceName) ||
                        localName.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                        !AllowedAttributes.Contains(localName))
                    {
                        return false;
                    }

                    var val = attr.Value;
                    if (val.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
                        val.Contains("url(", StringComparison.OrdinalIgnoreCase) ||
                        val.Contains("expression(", StringComparison.OrdinalIgnoreCase) ||
                        val.Contains('<') ||
                        val.Contains('>'))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
