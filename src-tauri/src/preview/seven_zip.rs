use std::{collections::HashSet, io};

use sevenz_rust2::{ArchiveReader, Password};

use super::*;

const MAX_DECODER_KIB: usize = 64 * 1024;
const MAX_MEMBERS: usize = 4096;
const INVALID: &str = "Cannot read the 7z archive within preview limits";

pub(super) fn directory(data: &[u8]) -> Result<Content> {
    let mut archive =
        ArchiveReader::new_with_memory_limit(Cursor::new(data), Password::empty(), MAX_DECODER_KIB)
            .map_err(|_| INVALID)?;
    archive.set_thread_count(1);
    let files = &archive.archive().files;
    if files.len() > MAX_MEMBERS
        || files
            .iter()
            .try_fold(0u64, |total, file| total.checked_add(file.size))
            .is_none_or(|total| total > MAX_EXPANDED)
    {
        return Err(INVALID.into());
    }

    let truncated = files.len() > MAX_ARCHIVE_ROWS;
    let mut entries = Vec::new();
    let mut names = HashSet::new();
    archive
        .for_each_entries(|file, reader| {
            if file.is_anti_item || (file.is_directory && (file.has_stream || file.size != 0)) {
                return Err(io::Error::other(INVALID).into());
            }
            let name: String = file.name.chars().take(768).collect();
            if name.is_empty() || !names.insert(name.clone()) {
                return Err(io::Error::other(INVALID).into());
            }
            let sha256 = if file.is_directory {
                None
            } else {
                let (size, sha256) =
                    stream_sha256(&mut reader.take(file.size + 1)).map_err(io::Error::other)?;
                if size != file.size {
                    return Err(io::Error::other(INVALID).into());
                }
                Some(sha256)
            };
            if entries.len() < MAX_ARCHIVE_ROWS {
                entries.push(ArchiveEntry {
                    name,
                    bytes: file.size,
                    packed: None,
                    crc: file.has_crc.then(|| format!("{:08x}", file.crc)),
                    sha256,
                });
            }
            Ok(true)
        })
        .map_err(|_| INVALID)?;

    Ok(Content::Archive {
        entries,
        truncated,
        document: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn previews_solid_7z_members_and_rejects_bad_payloads() {
        // Generated with 7-Zip using one solid block and no timestamps.
        let mut archive = STANDARD
            .decode(concat!(
                "N3q8ryccAASdeKAwZwAAAAAAAAAgAAAAAAAAAMJDfW8BABxmaXJzdCBmaXh0",
                "dXJlCnNlY29uZCBmaXh0dXJlCgAAAIEzB64P0B3SfJ8/R0EtHqDWMwgy78yZby5b",
                "D2bJTzDlGeDIOJvShw/HdD4zKqKIFcN9d6quAsoJ0RUFInuVdF884CbyFwYhAQlGAA",
                "cLAQABIwMBAQVdABAAAAxWCgEDCTyyAAA=",
            ))
            .unwrap();
        let Content::Archive {
            entries,
            truncated: false,
            ..
        } = preview_data("sample.7z", &archive, TextEncoding::Auto).unwrap()
        else {
            panic!("expected 7z archive preview");
        };
        assert_eq!(entries.len(), 2);
        for (entry, (name, bytes)) in entries.iter().zip([
            ("a.txt", &b"first fixture\n"[..]),
            ("b.txt", &b"second fixture\n"[..]),
        ]) {
            assert_eq!(entry.name, name);
            assert_eq!(entry.bytes, bytes.len() as u64);
            assert_eq!(entry.sha256, Some(format!("{:x}", Sha256::digest(bytes))));
        }
        archive[36] ^= 0x01;
        assert!(matches!(
            preview_data("sample.7z", &archive, TextEncoding::Auto).unwrap(),
            Content::Binary { .. },
        ));
    }
}
