using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Services.Security;
using Xunit;

namespace Spokes_Server.Tests.Core.Helpers;

public class AlbumMetadataHelperTests
{
    [Theory]
    [InlineData("OLYMPUS DIGITAL CAMERA")]
    [InlineData("  sony dsc  ")]
    [InlineData("DCF 1.0")]
    [InlineData("Exif_JPEG_PICTURE")]
    [InlineData("   \t\r\n  ")]
    public void SanitizeExifCaption_FiltersBoilerplateCameraFirmwareStrings(string raw)
    {
        Assert.Null(AlbumMetadataHelper.SanitizeExifCaption(raw));
    }

    [Fact]
    public void SanitizeExifCaption_PreservesGenuineMultilineCaption()
    {
        var input = "  First hike of the summer!\r\nSaw two moose near Pine Ridge.\0  ";
        var result = AlbumMetadataHelper.SanitizeExifCaption(input);
        Assert.Equal("First hike of the summer!\nSaw two moose near Pine Ridge.", result);
    }

    [Fact]
    public void SanitizeMetadata_DeduplicatesIdenticalExifTitleAndCaption_AndValidatesBounds()
    {
        var raw = new AlbumMediaMetadata
        {
            Title = "Sunset over Northstar Lake",
            Caption = "Sunset over Northstar Lake",
            CameraMake = "Northstar",
            CameraModel = "Northstar X100",
            Iso = 400,
            Aperture = "f/2.8",
            FocalLength = "35mm",
            ShutterSpeed = "1/500s",
            DateTakenUtc = new DateTime(2025, 7, 14, 18, 30, 0, DateTimeKind.Utc)
        };

        var clean = AlbumMetadataHelper.SanitizeMetadata(raw, filterExifBoilerplate: true);
        Assert.NotNull(clean);
        Assert.Null(clean!.Title);
        Assert.Equal("Sunset over Northstar Lake", clean.Caption);
        Assert.Equal("Northstar X100", clean.FormatCameraSummary());
        Assert.Equal("35mm · f/2.8 · 1/500s · ISO 400", clean.FormatExposureSummary());
    }

    [Fact]
    public void FormatPlainTextAsHtml_EscapesHtml_PreservesNewlines_AndAutoLinksSafeHttpUrlsOnly()
    {
        var raw = "<b>Hello</b>\nVisit https://example.test/trails, or javascript:alert(1)!";
        var html = AlbumMetadataHelper.FormatPlainTextAsHtml(raw);

        Assert.Contains("&lt;b&gt;Hello&lt;/b&gt;<br />", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://example.test/trails\" target=\"_blank\" rel=\"noopener noreferrer\" class=\"spokes-caption-link\">https://example.test/trails</a>,", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"javascript:", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EncryptAndDecryptMetadata_RoundtripsAndHidesPlaintextInCiphertext()
    {
        var crypto = new CryptoService();
        var key = crypto.GenerateAesKeyBase64();
        var wrongKey = crypto.GenerateAesKeyBase64();

        var original = new AlbumMediaMetadata
        {
            Title = "Pine Ridge Campfire",
            Caption = "Marshmallows after dusk",
            CameraMake = "Acme Optics",
            CameraModel = "M50",
            Iso = 1600
        };

        var cipher = AlbumMetadataHelper.EncryptMetadata(original, crypto, key);
        Assert.False(string.IsNullOrWhiteSpace(cipher));
        Assert.DoesNotContain("Pine Ridge", cipher!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Marshmallows", cipher!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Acme Optics", cipher!, StringComparison.OrdinalIgnoreCase);

        var decrypted = AlbumMetadataHelper.DecryptMetadata(cipher, crypto, key);
        Assert.NotNull(decrypted);
        Assert.Equal("Pine Ridge Campfire", decrypted!.Title);
        Assert.Equal("Marshmallows after dusk", decrypted.Caption);
        Assert.Equal("Acme Optics M50", decrypted.FormatCameraSummary());
        Assert.Equal(1600, decrypted.Iso);

        Assert.Null(AlbumMetadataHelper.DecryptMetadata(cipher, crypto, wrongKey));
    }

    [Fact]
    public void ExifMetadataJs_ParsesSyntheticJpegExifIptcXmpAndPngXmp_WithCanonicalPrecedence()
    {
        // Locate wwwroot/js/exifMetadata.js relative to the test binary
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? jsPath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "Spokes_Server", "wwwroot", "js", "exifMetadata.js");
            if (File.Exists(candidate))
            {
                jsPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(jsPath);

        var script = @"
const mod = require(process.argv[1]);

function u16be(v) { return [(v >> 8) & 0xff, v & 0xff]; }
function u32be(v) { return [(v >>> 24) & 0xff, (v >>> 16) & 0xff, (v >>> 8) & 0xff, v & 0xff]; }
function u16le(v) { return [v & 0xff, (v >> 8) & 0xff]; }
function u32le(v) { return [v & 0xff, (v >> 8) & 0xff, (v >>> 16) & 0xff, (v >>> 24) & 0xff]; }
function ascii(s) { return Array.from(Buffer.from(s, 'utf8')); }

// Build a synthetic JPEG with APP1 EXIF, APP13 IPTC, and APP1 XMP
function buildExifSegment() {
  // Little-endian TIFF: IFD0 has 4 entries (ImageDescription, Make, Model, ExifIFDPointer)
  const buf = [];
  buf.push(0x49, 0x49, 0x2a, 0x00, ...u32le(8)); // Header -> IFD0 at 8
  const ifd0Start = 8;
  const ifd0Size = 2 + 4 * 12 + 4; // 54
  const descStr = 'EXIF Fallback Caption\0';
  const makeStr = 'Northstar\0';
  const modelStr = 'X100\0';
  const dateStr = '2025:08:12 14:22:05\0';
  const lensStr = '35mm f/2 Prime\0';

  let cursor = ifd0Start + ifd0Size;
  const descOff = cursor; cursor += descStr.length;
  const makeOff = cursor; cursor += makeStr.length;
  const modelOff = cursor; cursor += modelStr.length;
  const exifIfdOff = cursor;
  const exifIfdSize = 2 + 6 * 12 + 4; // 78
  cursor += exifIfdSize;
  const expOff = cursor; cursor += 8;
  const fnumOff = cursor; cursor += 8;
  const dateOff = cursor; cursor += dateStr.length;
  const focalOff = cursor; cursor += 8;
  const lensOff = cursor; cursor += lensStr.length;

  buf.push(...u16le(4));
  buf.push(...u16le(0x010e), ...u16le(2), ...u32le(descStr.length), ...u32le(descOff));
  buf.push(...u16le(0x010f), ...u16le(2), ...u32le(makeStr.length), ...u32le(makeOff));
  buf.push(...u16le(0x0110), ...u16le(2), ...u32le(modelStr.length), ...u32le(modelOff));
  buf.push(...u16le(0x8769), ...u16le(4), ...u32le(1), ...u32le(exifIfdOff));
  buf.push(...u32le(0));

  buf.push(...ascii(descStr), ...ascii(makeStr), ...ascii(modelStr));

  // Exif Sub-IFD (6 entries)
  buf.push(...u16le(6));
  buf.push(...u16le(0x829a), ...u16le(5), ...u32le(1), ...u32le(expOff));
  buf.push(...u16le(0x829d), ...u16le(5), ...u32le(1), ...u32le(fnumOff));
  buf.push(...u16le(0x8827), ...u16le(3), ...u32le(1), ...u16le(400), 0, 0);
  buf.push(...u16le(0x9003), ...u16le(2), ...u32le(dateStr.length), ...u32le(dateOff));
  buf.push(...u16le(0x920a), ...u16le(5), ...u32le(1), ...u32le(focalOff));
  buf.push(...u16le(0xa434), ...u16le(2), ...u32le(lensStr.length), ...u32le(lensOff));
  buf.push(...u32le(0));

  buf.push(...u32le(1), ...u32le(500));   // 1/500s
  buf.push(...u32le(28), ...u32le(10));   // f/2.8
  buf.push(...ascii(dateStr));
  buf.push(...u32le(35), ...u32le(1));    // 35mm
  buf.push(...ascii(lensStr));

  const payload = [...ascii('Exif\0\0'), ...buf];
  return [0xff, 0xe1, ...u16be(payload.length + 2), ...payload];
}

function buildIptcSegment(title, caption) {
  const iptc = [];
  // UTF-8 marker 1:90
  iptc.push(0x1c, 1, 90, 0, 3, 0x1b, 0x25, 0x47);
  const tBytes = ascii(title);
  iptc.push(0x1c, 2, 5, ...u16be(tBytes.length), ...tBytes);
  const cBytes = ascii(caption);
  iptc.push(0x1c, 2, 120, ...u16be(cBytes.length), ...cBytes);

  const bim = [
    ...ascii('Photoshop 3.0\0'),
    ...ascii('8BIM'), 0x04, 0x04, 0x00, 0x00, ...u32be(iptc.length), ...iptc
  ];
  return [0xff, 0xed, ...u16be(bim.length + 2), ...bim];
}

function buildXmpSegment(title, caption) {
  const xml = `<x:xmpmeta><rdf:RDF><rdf:Description><dc:title><rdf:Alt><rdf:li xml:lang='x-default'>${title}</rdf:li></rdf:Alt></dc:title><dc:description><rdf:Alt><rdf:li xml:lang='x-default'>${caption}</rdf:li></rdf:Alt></dc:description></rdf:Description></rdf:RDF></x:xmpmeta>`;
  const payload = [...ascii('http://ns.adobe.com/xap/1.0/\0'), ...ascii(xml)];
  return [0xff, 0xe1, ...u16be(payload.length + 2), ...payload];
}

// 1. JPEG with EXIF + IPTC + XMP -> XMP takes precedence for title & caption, EXIF provides camera specs
const jpegAll = Uint8Array.from([0xff, 0xd8, ...buildExifSegment(), ...buildIptcSegment('IPTC Title', 'IPTC Caption'), ...buildXmpSegment('XMP &amp; Title', 'XMP Story Line'), 0xff, 0xd9]);
const resAll = mod.parseImageMetadata(jpegAll.buffer);

// 2. JPEG with EXIF + IPTC (no XMP) -> IPTC beats EXIF ImageDescription
const jpegIptc = Uint8Array.from([0xff, 0xd8, ...buildExifSegment(), ...buildIptcSegment('IPTC Object Title', 'IPTC Abstract Caption'), 0xff, 0xd9]);
const resIptc = mod.parseImageMetadata(jpegIptc.buffer);

// 3. PNG with iTXt XMP chunk
const pngXml = `<dc:title><rdf:Alt><rdf:li xml:lang='x-default'>PNG Title</rdf:li></rdf:Alt></dc:title><dc:description><rdf:Alt><rdf:li xml:lang='x-default'>PNG Caption</rdf:li></rdf:Alt></dc:description>`;
const itxtData = [...ascii('XML:com.adobe.xmp\0'), 0, 0, 0, 0, ...ascii(pngXml)];
const pngBuf = Uint8Array.from([
  0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
  ...u32be(itxtData.length), ...ascii('iTXt'), ...itxtData, 0, 0, 0, 0,
  0, 0, 0, 0, ...ascii('IEND'), 0, 0, 0, 0
]);
const resPng = mod.parseImageMetadata(pngBuf.buffer);

// 4. Garbage bytes -> null
const resGarbage = mod.parseImageMetadata(Uint8Array.from([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]).buffer);

console.log(JSON.stringify({ resAll, resIptc, resPng, resGarbage }));
";

        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(jsPath!);

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        var stdout = proc!.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);
        Assert.True(proc.ExitCode == 0, $"Node execution failed ({proc.ExitCode}): {stderr}");

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;

        var resAll = root.GetProperty("resAll");
        Assert.Equal("XMP & Title", resAll.GetProperty("title").GetString());
        Assert.Equal("XMP Story Line", resAll.GetProperty("caption").GetString());
        Assert.Equal("Northstar", resAll.GetProperty("cameraMake").GetString());
        Assert.Equal("X100", resAll.GetProperty("cameraModel").GetString());
        Assert.Equal("35mm f/2 Prime", resAll.GetProperty("lensModel").GetString());
        Assert.Equal("35mm", resAll.GetProperty("focalLength").GetString());
        Assert.Equal("f/2.8", resAll.GetProperty("aperture").GetString());
        Assert.Equal("1/500s", resAll.GetProperty("shutterSpeed").GetString());
        Assert.Equal(400, resAll.GetProperty("iso").GetInt32());
        Assert.Equal("2025-08-12T14:22:05.000Z", resAll.GetProperty("dateTakenUtc").GetString());

        var resIptc = root.GetProperty("resIptc");
        Assert.Equal("IPTC Object Title", resIptc.GetProperty("title").GetString());
        Assert.Equal("IPTC Abstract Caption", resIptc.GetProperty("caption").GetString());

        var resPng = root.GetProperty("resPng");
        Assert.Equal("PNG Title", resPng.GetProperty("title").GetString());
        Assert.Equal("PNG Caption", resPng.GetProperty("caption").GetString());

        Assert.Equal(JsonValueKind.Null, root.GetProperty("resGarbage").ValueKind);
    }
}
