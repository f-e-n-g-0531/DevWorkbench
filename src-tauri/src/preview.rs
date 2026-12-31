use std::io::{self, Cursor, Read};

use base64::{Engine, engine::general_purpose::STANDARD};
use image::{ImageFormat, ImageReader, Limits};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use zip::{ZipReadOptions, unstable::read::ZipIterable};

mod document;
mod rar;
mod seven_zip;

use crate::{
    repository::{ConflictSide, Diff, DiffSource, decode},
    svn_browser::SvnRemotePath,
    workspace::{Result, Workbench},
};

pub(crate) const MAX_BYTES: usize = 16 * 1024 * 1024;
const MAX_TEXT: usize = 2 * 1024 * 1024;
const MAX_HEX: usize = 4 * 1024;
const MAX_ARCHIVE_ROWS: usize = 1024;
const MAX_XML: u64 = 512 * 1024;
const MAX_OUTPUT: usize = 128 * 1024;
const MAX_EXPANDED: u64 = 32 * 1024 * 1024;

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum TextEncoding {
    Auto,
    Utf8,
    Utf16Le,
    Utf16Be,
    Utf32Le,
    Utf32Be,
    Gb18030,
}

#[derive(Serialize)]
pub struct Preview {
    sides: [Option<PreviewSide>; 2],
}

#[derive(Serialize)]
pub struct PreviewSide {
    bytes: usize,
    sha256: String,
    content: Content,
}

#[derive(Serialize)]
pub struct GitConflictPreview {
    object: String,
    file: PreviewSide,
}

#[derive(Serialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
enum Content {
    Text {
        text: String,
        encoding: &'static str,
    },
    Image {
        png: String,
        width: u32,
        height: u32,
    },
    Archive {
        entries: Vec<ArchiveEntry>,
        truncated: bool,
        #[serde(skip_serializing_if = "Option::is_none")]
        document: Option<document::Preview>,
    },
    Pdf,
    Binary {
        hex: String,
        truncated: bool,
    },
}

#[derive(Serialize)]
struct ArchiveEntry {
    name: String,
    bytes: u64,
    packed: Option<u64>,
    crc: Option<String>,
    sha256: Option<String>,
}

impl Workbench {
    pub(crate) fn diff_with_encoding(
        &self,
        id: &str,
        source: &DiffSource,
        encoding: TextEncoding,
        expected: &str,
    ) -> Result<Diff> {
        let bytes = self.diff_bytes(id, source)?;
        let sha256 = format!("{:x}", Sha256::digest(&bytes));
        if sha256 != expected {
            return Err("The diff changed. Open it again before changing its encoding".into());
        }
        let mut diff = match encoding {
            TextEncoding::Auto => decode(&bytes),
            _ => {
                let (text, encoding) = text(&bytes, encoding).ok_or("Cannot decode the diff")?;
                Diff {
                    text,
                    encoding,
                    sha256: None,
                }
            }
        };
        diff.sha256 = Some(sha256);
        Ok(diff)
    }

    pub fn git_tree_preview(&self, id: &str, revision: &str, path: &str) -> Result<PreviewSide> {
        let _slot = self
            .preview_gate
            .try_lock()
            .map_err(|_| "Another file preview is being read")?;
        let bytes = self.git_revision_file(id, revision, path, MAX_BYTES)?;
        PreviewSide::read(path, &bytes, TextEncoding::Auto)
    }

    pub fn git_conflict_preview(
        &self,
        id: &str,
        path: &str,
        side: ConflictSide,
    ) -> Result<Option<GitConflictPreview>> {
        let _slot = self
            .preview_gate
            .try_lock()
            .map_err(|_| "Another file preview is being read")?;
        self.git_conflict_file(id, path, side, MAX_BYTES)?
            .map(|(object, data)| {
                let file = PreviewSide::read(path, &data, TextEncoding::Auto)?;
                Ok(GitConflictPreview { object, file })
            })
            .transpose()
    }

    pub fn preview(
        &self,
        id: &str,
        source: &DiffSource,
        encoding: TextEncoding,
    ) -> Result<Preview> {
        let _slot = self
            .preview_gate
            .try_lock()
            .map_err(|_| "Another file preview is being read")?;
        let mut sides = [None, None];
        self.preview_contents(id, source, MAX_BYTES, |index, path, data| {
            sides[index] = Some(PreviewSide::read(path, data, encoding)?);
            Ok(())
        })?;
        if sides.iter().all(Option::is_none) {
            return Err("Neither side contains this file".into());
        }
        Ok(Preview { sides })
    }

    pub fn svn_remote_preview(
        &self,
        id: &str,
        location: &SvnRemotePath,
        encoding: TextEncoding,
    ) -> Result<Preview> {
        let _slot = self
            .preview_gate
            .try_lock()
            .map_err(|_| "Another file preview is being read")?;
        let data = self.svn_remote_file(id, location, MAX_BYTES)?;
        let side = PreviewSide::read(&location.path, &data, encoding)?;
        Ok(Preview {
            sides: [None, Some(side)],
        })
    }
}

impl PreviewSide {
    fn read(path: &str, data: &[u8], encoding: TextEncoding) -> Result<Self> {
        Ok(Self {
            bytes: data.len(),
            sha256: format!("{:x}", Sha256::digest(data)),
            content: preview_data(path, data, encoding)?,
        })
    }
}

fn preview_data(path: &str, data: &[u8], encoding: TextEncoding) -> Result<Content> {
    let extension = path
        .rsplit_once('.')
        .map(|(_, extension)| extension.to_ascii_lowercase());
    let extension = extension.as_deref().unwrap_or_default();
    // A Git LFS pointer remains a text file regardless of its extension.
    if data.len() <= MAX_TEXT && data.starts_with(b"version https://git-lfs.github.com/spec/v1\n") {
        return Ok(text(data, encoding).map_or_else(
            || binary_preview(data),
            |(text, encoding)| Content::Text { text, encoding },
        ));
    }
    if extension == "pdf" {
        return Ok(if is_pdf(path, data) {
            Content::Pdf
        } else {
            binary_preview(data)
        });
    }
    if matches!(extension, "rar" | "cbr") {
        return Ok(rar::directory(data).unwrap_or_else(|_| binary_preview(data)));
    }
    if extension == "7z" {
        return Ok(seven_zip::directory(data).unwrap_or_else(|_| binary_preview(data)));
    }
    let image_format = match extension {
        "dds" => Some(ImageFormat::Dds),
        "png" => Some(ImageFormat::Png),
        "jpg" | "jpeg" => Some(ImageFormat::Jpeg),
        "bmp" => Some(ImageFormat::Bmp),
        "gif" => Some(ImageFormat::Gif),
        "webp" => Some(ImageFormat::WebP),
        _ => None,
    };
    if let Some(format) = image_format {
        return Ok(image_preview(data, format).unwrap_or_else(|_| binary_preview(data)));
    }
    if let Some(format) = zip_format(extension) {
        return Ok(archive_preview(data, format).unwrap_or_else(|_| binary_preview(data)));
    }
    if matches!(
        extension,
        "tar" | "tgz" | "gz" | "tbz" | "tbz2" | "bz2" | "txz" | "xz" | "unitypackage"
    ) {
        return Ok(
            stream_archive_preview(path, extension, data).unwrap_or_else(|_| binary_preview(data))
        );
    }
    if data.len() <= MAX_TEXT
        && let Some((text, encoding)) = text(data, encoding)
    {
        return Ok(Content::Text { text, encoding });
    }
    Ok(binary_preview(data))
}

fn zip_format(extension: &str) -> Option<&'static str> {
    Some(match extension {
        "docx" | "docm" | "dotx" | "dotm" => "docx",
        "xlsx" | "xlsm" | "xltx" | "xltm" => "xlsx",
        "pptx" | "pptm" | "ppsx" | "ppsm" | "potx" | "potm" => "pptx",
        "odt" | "odg" | "ott" => "odt",
        "ods" | "ots" => "ods",
        "odp" | "otp" => "odp",
        "zip" | "zipx" | "jar" | "war" | "ear" | "aar" | "apk" | "aab" | "ipa" | "whl"
        | "nupkg" | "snupkg" | "vsix" | "epub" | "xpi" | "kmz" | "cbz" | "msix" | "appx"
        | "xps" | "oxps" => "zip",
        _ => return None,
    })
}

pub(crate) fn is_pdf(path: &str, data: &[u8]) -> bool {
    path.rsplit_once('.')
        .is_some_and(|(_, ext)| ext.eq_ignore_ascii_case("pdf"))
        && matches!(
            data.get(..9),
            Some(
                [
                    b'%',
                    b'P',
                    b'D',
                    b'F',
                    b'-',
                    b'1',
                    b'.',
                    b'0'..=b'7',
                    b'\r' | b'\n'
                ] | [
                    b'%',
                    b'P',
                    b'D',
                    b'F',
                    b'-',
                    b'2',
                    b'.',
                    b'0',
                    b'\r' | b'\n'
                ]
            )
        )
        && data[data.len().saturating_sub(1024)..]
            .trim_ascii_end()
            .ends_with(b"%%EOF")
}

fn binary_preview(data: &[u8]) -> Content {
    let mut hex = String::new();
    use std::fmt::Write;
    for (index, chunk) in data[..data.len().min(MAX_HEX)].chunks(16).enumerate() {
        let _ = write!(hex, "{:08x}  ", index * 16);
        for byte in chunk {
            let _ = write!(hex, "{byte:02x} ");
        }
        hex.push('\n');
    }
    Content::Binary {
        hex,
        truncated: data.len() > MAX_HEX,
    }
}

fn text(data: &[u8], encoding: TextEncoding) -> Option<(String, &'static str)> {
    let utf16 = |little| {
        let bom = if little { &[0xff, 0xfe] } else { &[0xfe, 0xff] };
        let data = data.strip_prefix(bom).unwrap_or(data);
        let chunks = data.as_chunks::<2>();
        let units = chunks.0.iter().map(|unit| {
            if little {
                u16::from_le_bytes(*unit)
            } else {
                u16::from_be_bytes(*unit)
            }
        });
        let mut text = char::decode_utf16(units)
            .map(|unit| unit.unwrap_or('\u{fffd}'))
            .collect::<String>();
        if !chunks.1.is_empty() {
            text.push('\u{fffd}');
        }
        (text, if little { "UTF-16LE" } else { "UTF-16BE" })
    };
    let utf32 = |little| {
        let bom = if little {
            &[0xff, 0xfe, 0, 0]
        } else {
            &[0, 0, 0xfe, 0xff]
        };
        let data = data.strip_prefix(bom).unwrap_or(data);
        let chunks = data.as_chunks::<4>();
        let mut text = chunks
            .0
            .iter()
            .map(|unit| {
                let codepoint = if little {
                    u32::from_le_bytes(*unit)
                } else {
                    u32::from_be_bytes(*unit)
                };
                char::from_u32(codepoint).unwrap_or('\u{fffd}')
            })
            .collect::<String>();
        if !chunks.1.is_empty() {
            text.push('\u{fffd}');
        }
        (text, if little { "UTF-32LE" } else { "UTF-32BE" })
    };
    let value = match encoding {
        TextEncoding::Auto => {
            let decoded = decode(data);
            if decoded.encoding == "Binary"
                || decoded
                    .text
                    .chars()
                    .any(|ch| ch.is_control() && !matches!(ch, '\n' | '\r' | '\t' | '\u{000c}'))
            {
                return None;
            }
            (decoded.text, decoded.encoding)
        }
        TextEncoding::Utf8 => (
            String::from_utf8_lossy(data.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(data))
                .into_owned(),
            "UTF-8",
        ),
        TextEncoding::Utf16Le => utf16(true),
        TextEncoding::Utf16Be => utf16(false),
        TextEncoding::Utf32Le => utf32(true),
        TextEncoding::Utf32Be => utf32(false),
        TextEncoding::Gb18030 => (
            encoding_rs::GB18030
                .decode_without_bom_handling(data)
                .0
                .into_owned(),
            "GB18030",
        ),
    };
    Some(value)
}

fn image_preview(data: &[u8], format: ImageFormat) -> Result<Content> {
    let mut reader = ImageReader::with_format(Cursor::new(data), format);
    let mut limits = Limits::default();
    limits.max_image_width = Some(4096);
    limits.max_image_height = Some(4096);
    limits.max_alloc = Some(48 * 1024 * 1024);
    reader.limits(limits);
    let decoder = reader
        .into_decoder()
        .map_err(|_| "The image format or size is unsupported")?;
    use image::ImageDecoder;
    let (width, height) = decoder.dimensions();
    if width == 0 || height == 0 || u64::from(width) * u64::from(height) > 8_000_000 {
        return Err("The image dimensions exceed the preview limit".into());
    }
    let decoded =
        image::DynamicImage::from_decoder(decoder).map_err(|_| "Cannot decode the image")?;
    let thumbnail = if width > 1024 || height > 1024 {
        decoded.thumbnail(1024, 1024)
    } else {
        decoded
    };
    let mut png = Cursor::new(Vec::new());
    thumbnail
        .write_to(&mut png, ImageFormat::Png)
        .map_err(|_| "Cannot encode the preview image")?;
    Ok(Content::Image {
        png: STANDARD.encode(png.into_inner()),
        width,
        height,
    })
}

fn archive_preview(data: &[u8], extension: &str) -> Result<Content> {
    let mut archive = ZipIterable::try_new(Cursor::new(data), zip::read::Config::default())
        .map_err(|_| "Cannot read the ZIP directory")?
        .enforce_header_consistency(true);
    let truncated = archive.len() > MAX_ARCHIVE_ROWS;
    let mut entries = Vec::new();
    let mut document = document::Document::new(extension);
    let mut content_reader = Cursor::new(data);
    for entry in archive
        .files()
        .map_err(|_| "Cannot read the ZIP entries")?
        .take(MAX_ARCHIVE_ROWS)
    {
        let entry = entry.map_err(|_| "Cannot read the ZIP entry")?;
        let (name, size) = {
            let name: String = entry
                .name()
                .map_err(|_| "Invalid ZIP entry name")?
                .chars()
                .collect();
            entries.push(ArchiveEntry {
                name: name.chars().take(768).collect(),
                bytes: entry.size(),
                packed: Some(entry.compressed_size()),
                crc: Some(format!("{:08x}", entry.crc32())),
                sha256: None,
            });
            (name, entry.size())
        };
        if document.wants(&name, size) {
            let entry = entry
                .with_reader(&mut content_reader, ZipReadOptions::default())
                .map_err(|_| "Cannot open the document section")?;
            let mut xml = Vec::new();
            entry
                .take(size + 1)
                .read_to_end(&mut xml)
                .map_err(|_| "Cannot read the document section")?;
            if xml.len() as u64 != size {
                return Err("Document section has an invalid size".into());
            }
            document.add(name, xml)?;
        }
    }
    Ok(Content::Archive {
        entries,
        truncated,
        document: document.finish(truncated)?,
    })
}

fn stream_archive_preview(path: &str, extension: &str, data: &[u8]) -> Result<Content> {
    let reader: Box<dyn Read> = match extension {
        "tar" => Box::new(data),
        "gz" | "tgz" | "unitypackage" => Box::new(flate2::bufread::MultiGzDecoder::new(data)),
        "bz2" | "tbz" | "tbz2" => Box::new(bzip2::bufread::MultiBzDecoder::new(data)),
        "xz" | "txz" => {
            let flags = xz2::stream::CONCATENATED;
            let stream = xz2::stream::Stream::new_stream_decoder(16 * 1024 * 1024, flags)
                .map_err(|_| "Cannot initialize the bounded XZ decoder")?;
            Box::new(xz2::bufread::XzDecoder::new_stream(data, stream))
        }
        _ => return Err("Unsupported archive format".into()),
    };
    let mut reader = reader.take(MAX_EXPANDED + 1);
    let nested_tar = path
        .rsplit_once('.')
        .is_some_and(|(name, _)| name.to_ascii_lowercase().ends_with(".tar"));
    let tar = nested_tar
        || matches!(
            extension,
            "tar" | "tgz" | "tbz" | "tbz2" | "txz" | "unitypackage"
        );
    let (entries, truncated) = if tar {
        tar_entries(&mut reader, extension == "tar")?
    } else {
        let name = path
            .rsplit('/')
            .next()
            .and_then(|name| name.rsplit_once('.'))
            .map_or("data", |(stem, _)| stem);
        let (bytes, sha256) = stream_sha256(&mut reader)?;
        (
            vec![ArchiveEntry {
                name: name.chars().take(768).collect(),
                bytes,
                packed: Some(data.len() as u64),
                crc: None,
                sha256: Some(sha256),
            }],
            false,
        )
    };
    if reader.limit() == 0 {
        return Err("Expanded archive exceeds the 32 MiB preview limit".into());
    }
    Ok(Content::Archive {
        entries,
        truncated,
        document: None,
    })
}

fn tar_entries(mut reader: impl Read, uncompressed: bool) -> Result<(Vec<ArchiveEntry>, bool)> {
    let mut archive = tar::Archive::new(&mut reader);
    let mut entries = Vec::new();
    let mut truncated = false;
    let mut long_name = None;
    let mut iter = archive
        .entries()
        .map_err(|_| "Cannot read TAR entries")?
        .raw(true);
    for (offset, entry) in (&mut iter).enumerate() {
        let mut entry = entry.map_err(|_| "Invalid TAR entry")?;
        if entries.len() == MAX_ARCHIVE_ROWS || offset >= 4096 {
            truncated = true;
            break;
        }
        let kind = entry.header().entry_type();
        if kind.is_gnu_longname() {
            let mut bytes = Vec::new();
            (&mut entry)
                .take(4097)
                .read_to_end(&mut bytes)
                .map_err(|_| "Cannot read TAR entry name")?;
            if bytes.len() > 4096 {
                return Err("TAR entry name exceeds the size limit".into());
            }
            let name = bytes.split(|byte| *byte == 0).next().unwrap_or_default();
            long_name = Some(String::from_utf8_lossy(name).chars().take(768).collect());
            continue;
        }
        if kind.is_pax_local_extensions() {
            if entry.size() > 4096 {
                return Err("TAR extended metadata exceeds the size limit".into());
            }
            if let Some(properties) = entry
                .pax_extensions()
                .map_err(|_| "Invalid TAR extended metadata")?
            {
                for property in properties {
                    let property = property.map_err(|_| "Invalid TAR extended metadata")?;
                    if property.key_bytes() == b"path" {
                        long_name = Some(
                            String::from_utf8_lossy(property.value_bytes())
                                .chars()
                                .take(768)
                                .collect(),
                        );
                    }
                }
            }
            continue;
        }
        if kind.is_gnu_longlink() || kind.is_pax_global_extensions() {
            continue;
        }
        let bytes = entry.size();
        let sha256 = if kind.is_file() {
            let (read, digest) = stream_sha256(&mut entry)?;
            if read != bytes {
                return Err("TAR entry is truncated".into());
            }
            Some(digest)
        } else {
            None
        };
        let name = long_name.take().unwrap_or_else(|| {
            String::from_utf8_lossy(&entry.path_bytes())
                .chars()
                .take(768)
                .collect()
        });
        entries.push(ArchiveEntry {
            name,
            bytes,
            packed: uncompressed.then_some(bytes),
            crc: None,
            sha256,
        });
    }
    // Consume archive padding and any remaining members so compressed-stream checksums and the
    // output limit apply to the full logical stream, including data after the displayed entries.
    io::copy(&mut reader, &mut io::sink()).map_err(|_| "Cannot read the archive trailer")?;
    Ok((entries, truncated))
}

fn stream_sha256(reader: &mut impl Read) -> Result<(u64, String)> {
    let mut hash = Sha256::new();
    let bytes =
        io::copy(reader, &mut hash).map_err(|_| "Cannot read compressed archive contents")?;
    Ok((bytes, format!("{:x}", hash.finalize())))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decodes_explicit_utf32_and_limits_binary_sample() {
        assert_eq!(
            text(&[0, 0, 0x4e, 0x2d], TextEncoding::Utf32Be).unwrap().0,
            "中"
        );
        let Content::Binary { hex, truncated } =
            preview_data("data.bin", &[0; MAX_HEX + 1], TextEncoding::Auto).unwrap()
        else {
            panic!("expected binary");
        };
        assert!(truncated && hex.contains("00000ff0") && !hex.contains("00001000"));
    }

    fn document_zip(parts: &[(&str, &[u8])]) -> Vec<u8> {
        use std::io::Write;
        let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
        let options = zip::write::SimpleFileOptions::default()
            .compression_method(zip::CompressionMethod::Deflated);
        for (name, data) in parts {
            zip.start_file(*name, options).unwrap();
            zip.write_all(data).unwrap();
        }
        zip.finish().unwrap().into_inner()
    }

    #[test]
    fn reads_real_zip_entries_and_bounded_document_text() {
        let buffer = document_zip(&[
            ("word/document.xml", b"<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>fixture &amp; text</w:t></w:r><w:r><w:t>!</w:t></w:r></w:p></w:body></w:document>"),
            ("ignore.xml", b"<root>outside the document scope</root>"),
        ]);
        for path in ["sample.docx", "sample.dotm"] {
            let Content::Archive {
                entries,
                document: Some(document),
                ..
            } = preview_data(path, &buffer, TextEncoding::Auto).unwrap()
            else {
                panic!("{path} should produce a document preview");
            };
            assert_eq!(entries.len(), 2);
            let document = serde_json::to_value(document).unwrap();
            assert_eq!(
                document["sections"][0]["paragraphs"],
                serde_json::json!(["fixture & text!"])
            );
        }
        for path in ["sample.zip", "sample.appx", "sample.WHL", "sample.zipx"] {
            assert!(matches!(
                preview_data(path, &buffer, TextEncoding::Auto).unwrap(),
                Content::Archive { entries, document: None, .. } if entries.len() == 2
            ));
        }
        let invalid = document_zip(&[("word/document.xml", b"<!DOCTYPE d SYSTEM 'external'><d/>")]);
        assert!(matches!(
            preview_data("invalid.docx", &invalid, TextEncoding::Auto).unwrap(),
            Content::Binary { .. }
        ));
    }

    #[test]
    fn previews_sparse_xlsx_cells_and_ods_repeats_under_separate_budgets() {
        let oversized = vec![b'X'; MAX_XML as usize + 1];
        let xlsx = document_zip(&[
            ("xl/worksheets/sheet10.xml", &oversized),
            ("xl/worksheets/sheet2.xml", b"<x:worksheet xmlns:x='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><x:sheetData><x:row r='4'><x:c r='B4' t='s'><x:v>0</x:v></x:c><x:c r='D4' t='inlineStr'><x:is><x:t>inline</x:t></x:is></x:c><x:c r='E4'><x:f>1+2</x:f><x:v>3</x:v></x:c></x:row></x:sheetData></x:worksheet>"),
            ("xl/sharedStrings.xml", b"<sst><si><r><t>shared </t></r><r><t>&#x4e2d;</t></r></si></sst>"),
            ("xl/worksheets/sheet1.xml", b"<worksheet><sheetData/></worksheet>"),
        ]);
        let ods = document_zip(&[("content.xml", b"<office:document-content><office:body><office:spreadsheet><table:table table:name='Sample'><table:table-row table:number-rows-repeated='900000000'><table:table-cell table:number-columns-repeated='2'/><table:table-cell office:value='2'/><table:table-cell table:number-columns-repeated='900000000'><text:p>&lt;test&gt;</text:p></table:table-cell></table:table-row></table:table></office:spreadsheet></office:body></office:document-content>")]);
        let scratch = tempfile::tempdir().unwrap();
        let fixture = |name, bytes: Vec<u8>| {
            let path = scratch.path().join(name);
            std::fs::write(&path, bytes).unwrap();
            let file = std::fs::read(path).unwrap();
            let Content::Archive {
                document: Some(document),
                ..
            } = preview_data(name, &file, TextEncoding::Auto).unwrap()
            else {
                panic!("expected structured preview");
            };
            serde_json::to_value(document).unwrap()
        };
        let xlsx = fixture("data.xlsx", xlsx);
        assert_eq!(xlsx["sections"][0]["name"], "xl/worksheets/sheet1.xml");
        assert_eq!(
            xlsx["sections"][1]["rows"][0],
            serde_json::json!({
                "number": 4, "cells": ["", "shared 中", "", "inline", "3"]
            })
        );
        assert_eq!(xlsx["truncated"], true);
        let ods = fixture("data.ods", ods);
        assert_eq!(ods["sections"][0]["name"], "Sample");
        assert_eq!(ods["sections"][0]["columns"], 32);
        assert_eq!(ods["sections"][0]["rows"][0]["cells"][3], "<test>");
        assert!(ods["sections"][0]["rows"].as_array().unwrap().len() <= 256);
        assert_eq!(ods["truncated"], true);
    }

    #[test]
    fn streams_tar_gzip_bzip_and_xz_entries_under_expansion_limits() {
        let body = b"sample archive text\n";
        let mut archive = tar::Builder::new(Vec::new());
        let mut header = tar::Header::new_ustar();
        header.set_mode(0o644);
        header.set_size(body.len() as u64);
        archive
            .append_data(&mut header, "nested/sample.txt", &body[..])
            .unwrap();
        let tar = archive.into_inner().unwrap();
        let tgz = gzip_member(&tar);
        let tbz = bzip_member(&tar);
        let txz = xz_member(&tar);
        for (name, data) in [
            ("archive.tar", tar),
            ("archive.tgz", tgz.clone()),
            ("archive.unitypackage", tgz),
            ("archive.tar.bz2", tbz),
            ("archive.txz", txz),
        ] {
            let Content::Archive {
                entries, truncated, ..
            } = preview_data(name, &data, TextEncoding::Auto).unwrap()
            else {
                panic!("{name} should produce an archive preview");
            };
            assert!(!truncated);
            assert_eq!(entries.len(), 1);
            assert_eq!(entries[0].name, "nested/sample.txt");
            assert_eq!(entries[0].bytes, body.len() as u64);
            assert_eq!(
                entries[0].sha256,
                Some(format!("{:x}", Sha256::digest(body)))
            );
        }
        let mut gz = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::fast());
        io::copy(&mut io::repeat(b'0').take(MAX_EXPANDED + 1), &mut gz).unwrap();
        let gz = gz.finish().unwrap();
        assert!(matches!(
            preview_data("large.gz", &gz, TextEncoding::Auto).unwrap(),
            Content::Binary { .. }
        ));
        assert!(matches!(
            preview_data("invalid.tar.gz", b"invalid", TextEncoding::Auto).unwrap(),
            Content::Binary { .. }
        ));
    }

    fn gzip_member(data: &[u8]) -> Vec<u8> {
        use std::io::Write;
        let mut encoder = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::fast());
        encoder.write_all(data).unwrap();
        encoder.finish().unwrap()
    }

    fn bzip_member(data: &[u8]) -> Vec<u8> {
        use std::io::Write;
        let mut encoder = bzip2::write::BzEncoder::new(Vec::new(), bzip2::Compression::fast());
        encoder.write_all(data).unwrap();
        encoder.finish().unwrap()
    }

    fn xz_member(data: &[u8]) -> Vec<u8> {
        use std::io::Write;
        let mut encoder = xz2::write::XzEncoder::new(Vec::new(), 1);
        encoder.write_all(data).unwrap();
        encoder.finish().unwrap()
    }

    fn join_members(first: Vec<u8>, second: Vec<u8>) -> Vec<u8> {
        let mut joined = first;
        joined.extend(second);
        joined
    }

    #[test]
    fn previews_concatenated_gzip_bzip_and_xz_logical_data() {
        let mut padded = xz_member(b"first ");
        padded.extend([0; 4]); // XZ stream padding between members is a multiple of four bytes.
        let fixtures = [
            (
                "joined.gz",
                join_members(gzip_member(b"first "), gzip_member(b"gzip member")),
                b"first gzip member" as &[u8],
            ),
            (
                "joined.bz2",
                join_members(bzip_member(b"first "), bzip_member(b"bzip member")),
                b"first bzip member" as &[u8],
            ),
            (
                "joined.xz",
                join_members(padded, xz_member(b"xz member")),
                b"first xz member" as &[u8],
            ),
        ];
        for (path, data, expected) in fixtures {
            let Content::Archive {
                entries, truncated, ..
            } = preview_data(path, &data, TextEncoding::Auto).unwrap()
            else {
                panic!("{path} should produce an archive preview");
            };
            assert!(!truncated);
            assert_eq!(entries.len(), 1);
            assert_eq!(entries[0].bytes, expected.len() as u64);
            assert_eq!(
                entries[0].sha256,
                Some(format!("{:x}", Sha256::digest(expected)))
            );
        }
    }

    #[test]
    fn rejects_corrupt_later_compressed_member_and_cross_member_expansion() {
        let fixtures = [
            (
                "corrupt.gz",
                gzip_member(b"valid first member"),
                gzip_member(b"damaged later member"),
            ),
            (
                "corrupt.bz2",
                bzip_member(b"valid first member"),
                bzip_member(b"damaged later member"),
            ),
            (
                "corrupt.xz",
                xz_member(b"valid first member"),
                xz_member(b"damaged later member"),
            ),
        ];
        for (path, first, mut second) in fixtures {
            second.pop();
            let corrupt = join_members(first, second);
            assert!(matches!(
                preview_data(path, &corrupt, TextEncoding::Auto).unwrap(),
                Content::Binary { .. }
            ));
        }

        let body = vec![b'x'; MAX_EXPANDED as usize / 2 + 1];
        let oversized = join_members(gzip_member(&body), gzip_member(&body));
        assert!(matches!(
            preview_data("oversized.gz", &oversized, TextEncoding::Auto).unwrap(),
            Content::Binary { .. }
        ));
    }

    #[test]
    fn reads_tar_split_across_compressed_members() {
        let body = b"tar content split over members\n";
        let mut archive = tar::Builder::new(Vec::new());
        let mut header = tar::Header::new_ustar();
        header.set_mode(0o644);
        header.set_size(body.len() as u64);
        archive
            .append_data(&mut header, "split/sample.txt", &body[..])
            .unwrap();
        let tar = archive.into_inner().unwrap();
        let split = 512 + body.len() / 2;
        let fixtures = [
            (
                "split.tar.gz",
                join_members(gzip_member(&tar[..split]), gzip_member(&tar[split..])),
            ),
            (
                "split.tar.bz2",
                join_members(bzip_member(&tar[..split]), bzip_member(&tar[split..])),
            ),
            (
                "split.tar.xz",
                join_members(xz_member(&tar[..split]), xz_member(&tar[split..])),
            ),
        ];
        for (path, data) in fixtures {
            let Content::Archive {
                entries, truncated, ..
            } = preview_data(path, &data, TextEncoding::Auto).unwrap()
            else {
                panic!("{path} should produce an archive preview");
            };
            assert!(!truncated);
            assert_eq!(entries.len(), 1);
            assert_eq!(entries[0].name, "split/sample.txt");
            assert_eq!(entries[0].bytes, body.len() as u64);
            assert_eq!(
                entries[0].sha256,
                Some(format!("{:x}", Sha256::digest(body)))
            );
        }
    }

    #[test]
    fn drains_truncated_tar_before_accepting_later_members() {
        let mut archive = tar::Builder::new(Vec::new());
        let empty = [];
        for index in 0..=MAX_ARCHIVE_ROWS {
            let mut header = tar::Header::new_ustar();
            header.set_mode(0o644);
            header.set_size(0);
            archive
                .append_data(&mut header, format!("empty/{index}"), &empty[..])
                .unwrap();
        }
        let tar = archive.into_inner().unwrap();
        let first = gzip_member(&tar);
        let Content::Archive {
            entries, truncated, ..
        } = preview_data("many.tar.gz", &first, TextEncoding::Auto).unwrap()
        else {
            panic!("many.tar.gz should produce an archive preview");
        };
        assert!(truncated);
        assert_eq!(entries.len(), MAX_ARCHIVE_ROWS);

        let mut damaged = gzip_member(b"later member");
        damaged.pop();
        let corrupt = join_members(first, damaged);
        assert!(matches!(
            preview_data("many-corrupt.tar.gz", &corrupt, TextEncoding::Auto).unwrap(),
            Content::Binary { .. }
        ));
    }

    #[test]
    fn decodes_dxt1_to_a_sanitized_image() {
        let mut dds = vec![0u8; 136];
        dds[..4].copy_from_slice(b"DDS ");
        for (offset, value) in [
            (4, 124u32),
            (8, 0x81007),
            (12, 4),
            (16, 4),
            (20, 8),
            (76, 32),
            (80, 4),
            (108, 0x1000),
        ] {
            dds[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
        }
        dds[84..88].copy_from_slice(b"DXT1");
        dds[128..130].copy_from_slice(&0xf800u16.to_le_bytes());
        let Content::Image { width, height, png } =
            preview_data("fixture.dds", &dds, TextEncoding::Auto).unwrap()
        else {
            panic!("expected image")
        };
        assert_eq!((width, height), (4, 4));
        assert!(
            STANDARD
                .decode(png)
                .unwrap()
                .starts_with(b"\x89PNG\r\n\x1a\n")
        );
    }
}
