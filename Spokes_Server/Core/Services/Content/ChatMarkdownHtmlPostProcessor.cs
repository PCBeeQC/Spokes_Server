using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Parser;

namespace Spokes_Server.Core.Services.Content;

/// <summary>
/// DOM-based HTML post-processor for rendered chat markdown images and code blocks.
/// Parses sanitized HTML fragments via AngleSharp rather than regex substitution so literal
/// <c>&gt;</c>, <c>&lt;</c>, or quotes inside attributes such as <c>alt</c> can never break
/// out of an attribute or spoof <c>&lt;pre&gt;</c> wrappers into active HTML elements.
/// </summary>
public static class ChatMarkdownHtmlPostProcessor
{
    private static readonly Regex AspectRatioFragmentRegex = new(@"#ar=([0-9.]+)", RegexOptions.Compiled);
    private static readonly Regex SpokesMarkerRegex = new(@"SPOKES_MARKER_([a-zA-Z0-9]+)", RegexOptions.Compiled);
    private static readonly HtmlParser Parser = new();

    public static string ProcessRenderedHtml(
        string sanitizedHtml,
        Func<string, string> signUrl,
        string? channelKey,
        IReadOnlyDictionary<string, (string Code, int BlockIndex)>? codeMap = null,
        string? messageId = null,
        int maxInlineRawCodeChars = 8192,
        string copyLabel = "Copy",
        string copiedLabel = "Copied")
    {
        bool hasImg = !string.IsNullOrEmpty(sanitizedHtml) &&
                      sanitizedHtml.Contains("<img", StringComparison.OrdinalIgnoreCase);
        bool hasPre = !string.IsNullOrEmpty(sanitizedHtml) &&
                      sanitizedHtml.Contains("<pre", StringComparison.OrdinalIgnoreCase);

        if (!hasImg && !hasPre)
        {
            return sanitizedHtml;
        }

        using var document = Parser.ParseDocument("<!DOCTYPE html><html><body></body></html>");
        var body = document.Body!;
        var nodes = Parser.ParseFragment(sanitizedHtml, body);
        foreach (var node in nodes.ToArray())
        {
            body.AppendChild(node);
        }

        if (hasImg)
        {
            RewriteImages(document, body, signUrl, channelKey);
        }

        if (hasPre)
        {
            WrapPreBlocks(document, body, codeMap, messageId, maxInlineRawCodeChars, copyLabel, copiedLabel);
        }

        using var writer = new StringWriter();
        foreach (var child in body.ChildNodes)
        {
            child.ToHtml(writer, HtmlMarkupFormatter.Instance);
        }
        return writer.ToString();
    }

    private static void RewriteImages(
        IDocument document,
        IElement body,
        Func<string, string> signUrl,
        string? channelKey)
    {
        foreach (var img in body.QuerySelectorAll("img").ToList())
        {
            if (img.ClassList.Contains("klipy-watermark"))
            {
                continue;
            }

            var rawUrl = img.GetAttribute("src");
            if (string.IsNullOrEmpty(rawUrl))
            {
                continue;
            }

            var signedUrl = signUrl(rawUrl);
            bool isSignedSameOriginChatFile =
                !string.Equals(signedUrl, rawUrl, StringComparison.Ordinal) ||
                (signedUrl.StartsWith("/spokesapi/files/chat/", StringComparison.Ordinal) &&
                 signedUrl.Contains("t=", StringComparison.Ordinal));
            rawUrl = signedUrl;

            bool isKlipy =
                rawUrl.Contains("klipy.com", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("klipy.co", StringComparison.OrdinalIgnoreCase);

            var fragmentMatch = AspectRatioFragmentRegex.Match(rawUrl);
            string finalUrl = rawUrl;
            if (fragmentMatch.Success)
            {
                finalUrl = rawUrl.Replace(fragmentMatch.Value, "");
                img.SetAttribute("onload", "this.style.opacity='1'; this.parentElement.style.backgroundColor='transparent';");
            }

            if (isSignedSameOriginChatFile)
            {
                img.RemoveAttribute("src");
                img.SetAttribute("data-media-src", finalUrl);
                img.SetAttribute("data-media-priority", "chat");
                if (!string.IsNullOrEmpty(channelKey))
                {
                    img.SetAttribute("data-media-encrypted", "true");
                }
            }
            else
            {
                img.SetAttribute("src", finalUrl);
            }

            if (fragmentMatch.Success || isKlipy)
            {
                var wrapper = document.CreateElement("span");
                if (fragmentMatch.Success)
                {
                    wrapper.SetAttribute("class", "gif-container");
                    wrapper.SetAttribute("style", $"aspect-ratio: {fragmentMatch.Groups[1].Value};");
                }
                else
                {
                    wrapper.SetAttribute("class", "klipy-gif-container");
                }

                var parent = img.Parent;
                if (parent != null)
                {
                    parent.ReplaceChild(wrapper, img);
                    wrapper.AppendChild(img);

                    if (isKlipy)
                    {
                        var watermark = document.CreateElement("img");
                        watermark.SetAttribute("src", "/Klipy/KLIPY Light with logo.svg");
                        watermark.SetAttribute("class", "klipy-watermark");
                        watermark.SetAttribute("alt", string.Empty);
                        watermark.SetAttribute("aria-hidden", "true");
                        wrapper.AppendChild(watermark);
                    }
                }
            }
        }
    }

    private static void WrapPreBlocks(
        IDocument document,
        IElement body,
        IReadOnlyDictionary<string, (string Code, int BlockIndex)>? codeMap,
        string? messageId,
        int maxInlineRawCodeChars,
        string copyLabel,
        string copiedLabel)
    {
        foreach (var pre in body.QuerySelectorAll("pre").ToList())
        {
            if (pre.ParentElement?.ClassList.Contains("code-block-wrapper") == true)
            {
                continue;
            }

            string? rawCodeValue = null;
            string? copyMsgId = null;
            string? copyCodeIdx = null;

            if (codeMap is { Count: > 0 })
            {
                var markerMatch = SpokesMarkerRegex.Match(pre.TextContent);
                if (markerMatch.Success)
                {
                    var id = markerMatch.Groups[1].Value;
                    if (codeMap.TryGetValue(id, out var mappedEntry) && !string.IsNullOrEmpty(mappedEntry.Code))
                    {
                        if (mappedEntry.Code.Length <= maxInlineRawCodeChars)
                        {
                            rawCodeValue = mappedEntry.Code;
                        }
                        else if (!string.IsNullOrEmpty(messageId))
                        {
                            copyMsgId = messageId;
                            copyCodeIdx = mappedEntry.BlockIndex.ToString();
                        }
                    }

                    RemoveMarkerNodes(pre, $"SPOKES_MARKER_{id}");
                }
            }

            var wrapper = document.CreateElement("div");
            wrapper.SetAttribute("class", "code-block-wrapper");

            var button = document.CreateElement("button");
            button.SetAttribute("type", "button");
            button.SetAttribute("class", "copy-code-btn");
            button.SetAttribute("data-copied-label", copiedLabel);
            if (rawCodeValue != null)
            {
                button.SetAttribute("data-raw-code", rawCodeValue);
            }
            else if (copyMsgId != null && copyCodeIdx != null)
            {
                button.SetAttribute("data-copy-msg-id", copyMsgId);
                button.SetAttribute("data-copy-code-idx", copyCodeIdx);
            }

            var svg = document.CreateElement("svg");
            svg.SetAttribute("class", "copy-code-icon");
            svg.SetAttribute("viewBox", "0 0 24 24");
            svg.SetAttribute("aria-hidden", "true");
            var use = document.CreateElement("use");
            use.SetAttribute("href", "#spokes-icon-copy");
            svg.AppendChild(use);

            button.AppendChild(svg);
            button.AppendChild(document.CreateTextNode(copyLabel));

            var parent = pre.Parent;
            if (parent != null)
            {
                parent.ReplaceChild(wrapper, pre);
                wrapper.AppendChild(button);
                wrapper.AppendChild(pre);
            }
        }
    }

    private static void RemoveMarkerNodes(INode root, string markerToken)
    {
        foreach (var child in root.ChildNodes.ToArray())
        {
            if (child is IElement elem)
            {
                if (string.Equals(elem.TextContent, markerToken, StringComparison.Ordinal))
                {
                    if (elem.NextSibling is IText nextText)
                    {
                        nextText.Data = StripLeadingNewline(nextText.Data);
                    }
                    elem.Parent?.RemoveChild(elem);
                    return;
                }

                RemoveMarkerNodes(elem, markerToken);
            }
            else if (child is IText text && text.Data.Contains(markerToken, StringComparison.Ordinal))
            {
                text.Data = StripMarkerFromText(text.Data, markerToken);
                return;
            }
        }
    }

    private static string StripLeadingNewline(string value)
    {
        if (value.StartsWith("\r\n", StringComparison.Ordinal)) return value[2..];
        if (value.StartsWith("\n", StringComparison.Ordinal)) return value[1..];
        return value;
    }

    private static string StripMarkerFromText(string data, string markerToken)
    {
        int idx = data.IndexOf(markerToken, StringComparison.Ordinal);
        if (idx < 0) return data;
        int end = idx + markerToken.Length;
        if (end < data.Length)
        {
            if (data[end] == '\r' && end + 1 < data.Length && data[end + 1] == '\n') end += 2;
            else if (data[end] == '\n') end += 1;
        }
        return data.Remove(idx, end - idx);
    }
}
