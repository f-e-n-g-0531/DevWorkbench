use super::{ArchiveEntry, Content, MAX_ARCHIVE_ROWS, Result};

#[path = "rar4.rs"]
mod rar4;

const SIGNATURE: &[u8] = b"Rar!\x1a\x07\x01\x00";

// The directory only reads clear headers, even for solid archives.
pub(super) fn directory(data: &[u8]) -> Result<Content> {
    if let Some(blocks) = data.strip_prefix(rar4::SIGNATURE) {
        return rar4::directory(blocks);
    }
    // RAR 5.0 stores each header and its packed payload in separate ranges.
    let mut remaining = data
        .strip_prefix(SIGNATURE)
        .ok_or("Unsupported RAR signature")?;
    let mut entries = Vec::new();
    let mut archive_header = false;
    for _ in 0..MAX_ARCHIVE_ROWS * 4 {
        let expected = read_u32(&mut remaining)?;
        let crc_data = remaining;
        let header_size = size(&mut remaining)?;
        // The RAR5 format caps the header data at 2 MiB.
        if header_size > 2 * 1024 * 1024 {
            return Err("RAR header exceeds the preview limit".into());
        }
        let mut header = take(&mut remaining, header_size)?;
        let mut crc = flate2::Crc::new();
        crc.update(&crc_data[..crc_data.len() - remaining.len()]);
        if crc.sum() != expected {
            return Err("Invalid RAR header CRC".into());
        }
        let kind = vint(&mut header)?;
        let flags = vint(&mut header)?;
        let extra = if flags & 1 != 0 {
            size(&mut header)?
        } else {
            0
        };
        let packed = if flags & 2 != 0 {
            size(&mut header)?
        } else {
            0
        };
        let mut fields = &header[..header
            .len()
            .checked_sub(extra)
            .ok_or("Invalid RAR extra area")?];
        take(&mut remaining, packed)?;
        if flags & 0x18 != 0 {
            return Err("Split RAR entries are unsupported".into());
        }
        match kind {
            1 if !archive_header => {
                if vint(&mut fields)? & 1 != 0 {
                    return Err("Multi-volume RAR archives are unsupported".into());
                }
                archive_header = true;
            }
            2 if archive_header => {
                if entries.len() == MAX_ARCHIVE_ROWS {
                    return Ok(Content::Archive {
                        entries,
                        truncated: true,
                        document: None,
                    });
                }
                entries.push(file_entry(fields, packed)?);
            }
            3 if archive_header => {} // Service data, such as quick-open records.
            5 if archive_header => {
                if vint(&mut fields)? & 1 != 0 {
                    return Err("Multi-volume RAR archives are unsupported".into());
                }
                return Ok(Content::Archive {
                    entries,
                    truncated: false,
                    document: None,
                });
            }
            _ => return Err("Unsupported RAR header".into()),
        }
    }
    Ok(Content::Archive {
        entries,
        truncated: true,
        document: None,
    })
}

fn file_entry(mut fields: &[u8], packed: usize) -> Result<ArchiveEntry> {
    let flags = vint(&mut fields)?;
    let bytes = vint(&mut fields)?;
    if flags & 8 != 0 {
        return Err("Unknown RAR file size".into());
    }
    vint(&mut fields)?; // Attributes.
    if flags & 2 != 0 {
        read_u32(&mut fields)?;
    }
    let crc = if flags & 4 != 0 {
        Some(format!("{:08x}", read_u32(&mut fields)?))
    } else {
        None
    };
    vint(&mut fields)?; // Compression information.
    vint(&mut fields)?; // Host OS.
    let length = size(&mut fields)?;
    let name = std::str::from_utf8(take(&mut fields, length)?)
        .map_err(|_| "Invalid RAR entry name")?
        .chars()
        .take(768)
        .collect();
    Ok(ArchiveEntry {
        name,
        bytes,
        packed: Some(packed as u64),
        crc,
        sha256: None,
    })
}

fn take<'a>(input: &mut &'a [u8], count: usize) -> Result<&'a [u8]> {
    let (value, rest) = input
        .split_at_checked(count)
        .ok_or("Truncated RAR archive")?;
    *input = rest;
    Ok(value)
}

fn read_u32(input: &mut &[u8]) -> Result<u32> {
    Ok(u32::from_le_bytes(take(input, 4)?.try_into().unwrap()))
}

fn size(input: &mut &[u8]) -> Result<usize> {
    usize::try_from(vint(input)?).map_err(|_| "Invalid RAR size".into())
}

fn vint(input: &mut &[u8]) -> Result<u64> {
    let mut value = 0u64;
    for shift in (0..64).step_by(7) {
        let byte = take(input, 1)?[0];
        if shift == 63 && byte > 1 {
            break;
        }
        value |= u64::from(byte & 0x7f) << shift;
        if byte & 0x80 == 0 {
            return Ok(value);
        }
    }
    Err("Invalid RAR integer".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn block(archive: &mut Vec<u8>, fields: &[u8], payload: &[u8]) {
        let mut data = vec![u8::try_from(fields.len()).unwrap()];
        data.extend_from_slice(fields);
        let mut crc = flate2::Crc::new();
        crc.update(&data);
        archive.extend_from_slice(&crc.sum().to_le_bytes());
        archive.extend_from_slice(&data);
        archive.extend_from_slice(payload);
    }

    #[test]
    fn reads_rar5_metadata_without_decoding_or_opening_the_entry_path() {
        let mut archive = SIGNATURE.to_vec();
        block(&mut archive, &[1, 0, 0], &[]);
        let mut fields = vec![2, 2, 3, 4, 17, 0];
        fields.extend_from_slice(&0x1234abcd_u32.to_le_bytes());
        fields.extend_from_slice(&[0, 1, 9]);
        fields.extend_from_slice(b"../a.html");
        block(&mut archive, &fields, b"XYZ");
        block(&mut archive, &[5, 0, 0], &[]);
        let scratch = tempfile::tempdir().unwrap();
        let file = scratch.path().join("archive.rar");
        std::fs::write(&file, &archive).unwrap();
        let Content::Archive {
            entries, truncated, ..
        } = directory(&std::fs::read(file).unwrap()).unwrap()
        else {
            panic!("expected RAR directory");
        };
        assert!(!truncated);
        assert_eq!(entries[0].name, "../a.html");
        assert_eq!(entries[0].bytes, 17);
        assert_eq!(entries[0].packed, Some(3));
        assert_eq!(entries[0].crc.as_deref(), Some("1234abcd"));
        assert!(!scratch.path().join("a.html").exists());
        assert!(directory(&archive[..archive.len() - 2]).is_err());
        archive[SIGNATURE.len()] ^= 1;
        assert!(directory(&archive).is_err());
    }
}
