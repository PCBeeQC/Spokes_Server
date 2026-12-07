(function (root, factory) {
    const api = factory();
    if (typeof module === 'object' && module.exports) {
        module.exports = api;
    }
    if (root) {
        root.spokesExifMetadata = api;
    }
})(typeof window !== 'undefined' ? window : globalThis, function () {
    'use strict';

    const MAX_HEADER_BYTES = 262144; // 256 KB covers JPEG APP1/APP13/XMP and PNG metadata chunks
    const utf8Decoder = new TextDecoder('utf-8', { fatal: false });
    const latin1Decoder = new TextDecoder('iso-8859-1', { fatal: false });

    function decodeAscii(bytes, start, length) {
        let end = start + length;
        while (end > start && bytes[end - 1] === 0) end--;
        if (end <= start) return '';
        const slice = bytes.subarray(start, end);
        // Prefer UTF-8 (handles Lightroom/modern UTF-8 in EXIF cleanly) with fallback
        return utf8Decoder.decode(slice).replace(/\0/g, '').trim();
    }

    function unescapeXml(str) {
        if (!str) return '';
        return str
            .replace(/&#x([0-9a-fA-F]+);/g, (_, hex) => {
                const cp = parseInt(hex, 16);
                return Number.isFinite(cp) ? String.fromCodePoint(cp) : '';
            })
            .replace(/&#([0-9]+);/g, (_, dec) => {
                const cp = parseInt(dec, 10);
                return Number.isFinite(cp) ? String.fromCodePoint(cp) : '';
            })
            .replace(/&apos;/g, "'")
            .replace(/&quot;/g, '"')
            .replace(/&gt;/g, '>')
            .replace(/&lt;/g, '<')
            .replace(/&amp;/g, '&')
            .trim();
    }

    function formatExposureTime(num, den) {
        if (!den || num <= 0) return null;
        const seconds = num / den;
        if (!Number.isFinite(seconds) || seconds <= 0) return null;
        if (seconds >= 1) {
            const rounded = Math.round(seconds * 10) / 10;
            return `${rounded % 1 === 0 ? rounded.toFixed(0) : rounded.toFixed(1)}s`;
        }
        const denom = Math.round(den / num);
        if (denom <= 1) return '1s';
        return `1/${denom}s`;
    }

    function formatAperture(num, den) {
        if (!den || num <= 0) return null;
        const val = num / den;
        if (!Number.isFinite(val) || val <= 0 || val > 256) return null;
        const rounded = Math.round(val * 10) / 10;
        return `f/${rounded % 1 === 0 ? rounded.toFixed(0) : rounded.toFixed(1)}`;
    }

    function formatFocalLength(num, den) {
        if (!den || num <= 0) return null;
        const val = num / den;
        if (!Number.isFinite(val) || val <= 0 || val > 10000) return null;
        const rounded = Math.round(val * 10) / 10;
        return `${rounded % 1 === 0 ? rounded.toFixed(0) : rounded.toFixed(1)}mm`;
    }

    function parseExifDate(str) {
        if (!str) return null;
        const m = str.match(/^(\d{4}):(\d{2}):(\d{2})\s+(\d{2}):(\d{2}):(\d{2})/);
        if (!m) return null;
        const year = parseInt(m[1], 10);
        const month = parseInt(m[2], 10);
        const day = parseInt(m[3], 10);
        const hour = parseInt(m[4], 10);
        const min = parseInt(m[5], 10);
        const sec = parseInt(m[6], 10);
        if (year < 1970 || year > 2100 || month < 1 || month > 12 || day < 1 || day > 31) return null;
        const dt = new Date(Date.UTC(year, month - 1, day, hour, min, sec));
        return Number.isNaN(dt.getTime()) ? null : dt.toISOString();
    }

    function parseTiffBlock(bytes, tiffStart, tiffLength, out) {
        if (tiffStart + 8 > bytes.length || tiffLength < 8) return;
        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        const endian0 = bytes[tiffStart];
        const endian1 = bytes[tiffStart + 1];
        let littleEndian;
        if (endian0 === 0x49 && endian1 === 0x49) {
            littleEndian = true;
        } else if (endian0 === 0x4D && endian1 === 0x4D) {
            littleEndian = false;
        } else {
            return;
        }

        if (view.getUint16(tiffStart + 2, littleEndian) !== 0x002A) return;
        const firstIfdOffset = view.getUint32(tiffStart + 4, littleEndian);
        const tiffEnd = Math.min(bytes.length, tiffStart + tiffLength);

        const readTagString = (type, count, valueOffsetPos) => {
            if (type !== 2 || count <= 0 || count > 16384) return null;
            let dataStart;
            if (count <= 4) {
                dataStart = valueOffsetPos;
            } else {
                const relOffset = view.getUint32(valueOffsetPos, littleEndian);
                dataStart = tiffStart + relOffset;
            }
            if (dataStart < tiffStart || dataStart + count > tiffEnd) return null;
            const s = decodeAscii(bytes, dataStart, count);
            return s || null;
        };

        const readTagRational = (type, count, valueOffsetPos) => {
            if ((type !== 5 && type !== 10) || count < 1) return null;
            const relOffset = view.getUint32(valueOffsetPos, littleEndian);
            const dataStart = tiffStart + relOffset;
            if (dataStart < tiffStart || dataStart + 8 > tiffEnd) return null;
            if (type === 5) {
                return [view.getUint32(dataStart, littleEndian), view.getUint32(dataStart + 4, littleEndian)];
            }
            return [view.getInt32(dataStart, littleEndian), view.getInt32(dataStart + 4, littleEndian)];
        };

        const readTagUint = (type, count, valueOffsetPos) => {
            if (count < 1) return null;
            if (type === 3) {
                return view.getUint16(valueOffsetPos, littleEndian);
            }
            if (type === 4) {
                return view.getUint32(valueOffsetPos, littleEndian);
            }
            return null;
        };

        const walkIfd = (ifdRelOffset, isExifSubIfd) => {
            const ifdPos = tiffStart + ifdRelOffset;
            if (ifdPos < tiffStart || ifdPos + 2 > tiffEnd) return null;
            const entryCount = view.getUint16(ifdPos, littleEndian);
            if (entryCount > 512) return null;

            let exifSubIfdPointer = null;
            for (let i = 0; i < entryCount; i++) {
                const entryPos = ifdPos + 2 + i * 12;
                if (entryPos + 12 > tiffEnd) break;
                const tag = view.getUint16(entryPos, littleEndian);
                const type = view.getUint16(entryPos + 2, littleEndian);
                const count = view.getUint32(entryPos + 4, littleEndian);
                const valPos = entryPos + 8;

                if (!isExifSubIfd) {
                    if (tag === 0x010E) {
                        const desc = readTagString(type, count, valPos);
                        if (desc) out.exifDescription = desc;
                    } else if (tag === 0x010F) {
                        const make = readTagString(type, count, valPos);
                        if (make) out.cameraMake = make;
                    } else if (tag === 0x0110) {
                        const model = readTagString(type, count, valPos);
                        if (model) out.cameraModel = model;
                    } else if (tag === 0x8769) {
                        exifSubIfdPointer = readTagUint(type, count, valPos);
                    }
                } else {
                    if (tag === 0x829A) {
                        const r = readTagRational(type, count, valPos);
                        if (r) out.shutterSpeed = formatExposureTime(r[0], r[1]);
                    } else if (tag === 0x829D) {
                        const r = readTagRational(type, count, valPos);
                        if (r) out.aperture = formatAperture(r[0], r[1]);
                    } else if (tag === 0x8827) {
                        const iso = readTagUint(type, count, valPos);
                        if (iso && iso > 0) out.iso = iso;
                    } else if (tag === 0x9003) {
                        const dt = readTagString(type, count, valPos);
                        const isoDate = parseExifDate(dt);
                        if (isoDate) out.dateTakenUtc = isoDate;
                    } else if (tag === 0x920A) {
                        const r = readTagRational(type, count, valPos);
                        if (r) out.focalLength = formatFocalLength(r[0], r[1]);
                    } else if (tag === 0xA434) {
                        const lens = readTagString(type, count, valPos);
                        if (lens) out.lensModel = lens;
                    }
                }
            }
            return exifSubIfdPointer;
        };

        const exifPtr = walkIfd(firstIfdOffset, false);
        if (exifPtr && exifPtr > 0 && tiffStart + exifPtr < tiffEnd) {
            walkIfd(exifPtr, true);
        }
    }

    function extractXmpLangAlt(xml, tagName) {
        const blockRegex = new RegExp(`<${tagName}\\b[^>]*>([\\s\\S]*?)</${tagName}>`, 'i');
        const blockMatch = xml.match(blockRegex);
        if (!blockMatch) return null;
        const inner = blockMatch[1];
        // Prefer xml:lang="x-default", otherwise take first <rdf:li>
        const defaultLi = inner.match(/<rdf:li\b[^>]*xml:lang=["']x-default["'][^>]*>([\s\S]*?)<\/rdf:li>/i);
        if (defaultLi) {
            const val = unescapeXml(defaultLi[1]);
            if (val) return val;
        }
        const anyLi = inner.match(/<rdf:li\b[^>]*>([\s\S]*?)<\/rdf:li>/i);
        if (anyLi) {
            const val = unescapeXml(anyLi[1]);
            if (val) return val;
        }
        return null;
    }

    function parseXmpXml(xml, out) {
        if (!xml) return;
        const dcTitle = extractXmpLangAlt(xml, 'dc:title');
        if (dcTitle && !out.xmpTitle) out.xmpTitle = dcTitle;

        const dcDesc = extractXmpLangAlt(xml, 'dc:description');
        if (dcDesc && !out.xmpDescription) out.xmpDescription = dcDesc;

        const headlineEl = xml.match(/<photoshop:Headline\b[^>]*>([\s\S]*?)<\/photoshop:Headline>/i);
        if (headlineEl && !out.xmpHeadline) {
            const val = unescapeXml(headlineEl[1]);
            if (val) out.xmpHeadline = val;
        } else {
            const headlineAttr = xml.match(/photoshop:Headline=["']([^"']+)["']/i);
            if (headlineAttr && !out.xmpHeadline) {
                const val = unescapeXml(headlineAttr[1]);
                if (val) out.xmpHeadline = val;
            }
        }
    }

    function parseIptcIim(bytes, start, length, out) {
        const end = Math.min(bytes.length, start + length);
        let pos = start;
        let isUtf8 = false;
        const rawEntries = [];

        while (pos + 5 <= end) {
            if (bytes[pos] !== 0x1C) {
                pos++;
                continue;
            }
            const record = bytes[pos + 1];
            const dataset = bytes[pos + 2];
            let size = (bytes[pos + 3] << 8) | bytes[pos + 4];
            pos += 5;

            if (size & 0x8000) {
                // Extended dataset tag
                const extLenBytes = size & 0x7FFF;
                if (extLenBytes > 4 || pos + extLenBytes > end) break;
                size = 0;
                for (let b = 0; b < extLenBytes; b++) {
                    size = (size << 8) | bytes[pos + b];
                }
                pos += extLenBytes;
            }

            if (pos + size > end) break;
            const dataSlice = bytes.subarray(pos, pos + size);
            pos += size;

            if (record === 1 && dataset === 90) {
                // ESC % G indicates UTF-8
                if (size >= 3 && dataSlice[0] === 0x1B && dataSlice[1] === 0x25 && dataSlice[2] === 0x47) {
                    isUtf8 = true;
                }
            } else if (record === 2 && (dataset === 5 || dataset === 105 || dataset === 120)) {
                rawEntries.push({ dataset, slice: dataSlice });
            }
        }

        const decoder = isUtf8 ? utf8Decoder : null;
        for (const entry of rawEntries) {
            let text;
            if (decoder) {
                text = decoder.decode(entry.slice).trim();
            } else {
                // Try UTF-8 if valid, otherwise fall back to ISO-8859-1
                try {
                    text = new TextDecoder('utf-8', { fatal: true }).decode(entry.slice).trim();
                } catch {
                    text = latin1Decoder.decode(entry.slice).trim();
                }
            }
            if (!text) continue;
            if (entry.dataset === 5 && !out.iptcTitle) out.iptcTitle = text;
            else if (entry.dataset === 105 && !out.iptcHeadline) out.iptcHeadline = text;
            else if (entry.dataset === 120 && !out.iptcCaption) out.iptcCaption = text;
        }
    }

    function parseApp13(bytes, start, length, out) {
        // Expect "Photoshop 3.0\0"
        const header = 'Photoshop 3.0';
        if (length < header.length + 1) return;
        for (let i = 0; i < header.length; i++) {
            if (bytes[start + i] !== header.charCodeAt(i)) return;
        }

        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        const end = Math.min(bytes.length, start + length);
        let pos = start + header.length + 1;

        while (pos + 12 <= end) {
            // 8BIM signature
            if (bytes[pos] !== 0x38 || bytes[pos + 1] !== 0x42 || bytes[pos + 2] !== 0x49 || bytes[pos + 3] !== 0x4D) {
                break;
            }
            const resourceId = view.getUint16(pos + 4, false);
            pos += 6;
            const nameLen = bytes[pos];
            pos += 1 + nameLen;
            if ((1 + nameLen) % 2 !== 0) pos++; // Pad to even length
            if (pos + 4 > end) break;
            const blockSize = view.getUint32(pos, false);
            pos += 4;
            if (pos + blockSize > end) break;

            if (resourceId === 0x0404) {
                parseIptcIim(bytes, pos, blockSize, out);
            }

            pos += blockSize;
            if (blockSize % 2 !== 0) pos++;
        }
    }

    function parseJpeg(bytes, out) {
        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        let pos = 2; // Skip SOI (FF D8)

        while (pos + 4 <= bytes.length) {
            if (bytes[pos] !== 0xFF) break;
            while (pos < bytes.length && bytes[pos] === 0xFF) pos++;
            if (pos >= bytes.length) break;

            const marker = bytes[pos];
            pos++;

            // SOS (DA) or EOI (D9) -> stop scanning headers
            if (marker === 0xDA || marker === 0xD9) break;
            // Standalone markers without length
            if (marker === 0x01 || (marker >= 0xD0 && marker <= 0xD8)) continue;

            if (pos + 2 > bytes.length) break;
            const segLen = view.getUint16(pos, false);
            if (segLen < 2) break;
            const segStart = pos + 2;
            const dataLen = segLen - 2;
            const availLen = Math.min(dataLen, bytes.length - segStart);

            if (marker === 0xE1 && availLen > 6) {
                // APP1: EXIF or XMP
                if (
                    bytes[segStart] === 0x45 && bytes[segStart + 1] === 0x78 &&
                    bytes[segStart + 2] === 0x69 && bytes[segStart + 3] === 0x66 &&
                    bytes[segStart + 4] === 0x00 && bytes[segStart + 5] === 0x00
                ) {
                    parseTiffBlock(bytes, segStart + 6, availLen - 6, out);
                } else {
                    const xmpPrefix = 'http://ns.adobe.com/xap/1.0/\0';
                    if (availLen > xmpPrefix.length) {
                        let matches = true;
                        for (let i = 0; i < xmpPrefix.length; i++) {
                            if (bytes[segStart + i] !== xmpPrefix.charCodeAt(i)) {
                                matches = false;
                                break;
                            }
                        }
                        if (matches) {
                            const xml = utf8Decoder.decode(bytes.subarray(segStart + xmpPrefix.length, segStart + availLen));
                            parseXmpXml(xml, out);
                        }
                    }
                }
            } else if (marker === 0xED && availLen > 14) {
                // APP13: Photoshop / IPTC
                parseApp13(bytes, segStart, availLen, out);
            }

            pos = segStart + dataLen;
        }
    }

    function parsePng(bytes, out) {
        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        let pos = 8; // Skip PNG signature

        while (pos + 12 <= bytes.length) {
            const length = view.getUint32(pos, false);
            const type = String.fromCharCode(bytes[pos + 4], bytes[pos + 5], bytes[pos + 6], bytes[pos + 7]);
            const dataStart = pos + 8;
            if (type === 'IDAT' || type === 'IEND') break;
            if (dataStart + length > bytes.length) break;

            if (type === 'eXIf') {
                parseTiffBlock(bytes, dataStart, length, out);
            } else if (type === 'tEXt' || type === 'iTXt') {
                let nulIdx = dataStart;
                const dataEnd = dataStart + length;
                while (nulIdx < dataEnd && bytes[nulIdx] !== 0) nulIdx++;
                const keyword = latin1Decoder.decode(bytes.subarray(dataStart, nulIdx));

                let text = null;
                if (type === 'tEXt' && nulIdx + 1 < dataEnd) {
                    text = latin1Decoder.decode(bytes.subarray(nulIdx + 1, dataEnd)).trim();
                } else if (type === 'iTXt' && nulIdx + 3 < dataEnd) {
                    const compressionFlag = bytes[nulIdx + 1];
                    if (compressionFlag === 0) {
                        // Skip compression flag (1), compression method (1), language tag\0, translated keyword\0
                        let p = nulIdx + 3;
                        while (p < dataEnd && bytes[p] !== 0) p++;
                        p++;
                        while (p < dataEnd && bytes[p] !== 0) p++;
                        p++;
                        if (p < dataEnd) {
                            text = utf8Decoder.decode(bytes.subarray(p, dataEnd)).trim();
                        }
                    }
                }

                if (text) {
                    if (keyword === 'XML:com.adobe.xmp') {
                        parseXmpXml(text, out);
                    } else if (keyword === 'Title' && !out.pngTitle) {
                        out.pngTitle = text;
                    } else if ((keyword === 'Description' || keyword === 'Comment') && !out.pngDescription) {
                        out.pngDescription = text;
                    }
                }
            }

            pos = dataStart + length + 4; // +4 CRC
        }
    }

    function parseImageMetadata(arrayBuffer) {
        if (!arrayBuffer || arrayBuffer.byteLength < 12) return null;
        const bytes = new Uint8Array(arrayBuffer);
        const raw = {};

        try {
            if (bytes[0] === 0xFF && bytes[1] === 0xD8) {
                parseJpeg(bytes, raw);
            } else if (
                bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4E && bytes[3] === 0x47 &&
                bytes[4] === 0x0D && bytes[5] === 0x0A && bytes[6] === 0x1A && bytes[7] === 0x0A
            ) {
                parsePng(bytes, raw);
            } else {
                return null;
            }
        } catch {
            return null;
        }

        // Canonical priority matching Lightroom / Apple Photos / SmugMug:
        // Title: XMP dc:title -> IPTC 2:05 ObjectName -> IPTC 2:105 Headline -> XMP photoshop:Headline -> PNG Title
        const title = raw.xmpTitle || raw.iptcTitle || raw.iptcHeadline || raw.xmpHeadline || raw.pngTitle || null;
        // Caption: XMP dc:description -> IPTC 2:120 Caption/Abstract -> EXIF ImageDescription -> PNG Description
        const caption = raw.xmpDescription || raw.iptcCaption || raw.exifDescription || raw.pngDescription || null;

        const result = {};
        if (title) result.title = title;
        if (caption) result.caption = caption;
        if (raw.cameraMake) result.cameraMake = raw.cameraMake;
        if (raw.cameraModel) result.cameraModel = raw.cameraModel;
        if (raw.lensModel) result.lensModel = raw.lensModel;
        if (raw.focalLength) result.focalLength = raw.focalLength;
        if (raw.aperture) result.aperture = raw.aperture;
        if (raw.shutterSpeed) result.shutterSpeed = raw.shutterSpeed;
        if (raw.iso) result.iso = raw.iso;
        if (raw.dateTakenUtc) result.dateTakenUtc = raw.dateTakenUtc;

        return Object.keys(result).length > 0 ? result : null;
    }

    async function extractFromFile(file) {
        if (!file || typeof file.slice !== 'function') return null;
        const type = (file.type || '').toLowerCase();
        const name = (file.name || '').toLowerCase();
        const isSupported =
            type === 'image/jpeg' || type === 'image/jpg' || type === 'image/png' ||
            name.endsWith('.jpg') || name.endsWith('.jpeg') || name.endsWith('.png');
        if (!isSupported) return null;

        try {
            const slice = file.slice(0, Math.min(file.size || MAX_HEADER_BYTES, MAX_HEADER_BYTES));
            const buffer = await slice.arrayBuffer();
            return parseImageMetadata(buffer);
        } catch {
            return null;
        }
    }

    return {
        parseImageMetadata,
        extractFromFile
    };
});
