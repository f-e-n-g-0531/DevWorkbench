use super::{ArchiveEntry, Content, MAX_ARCHIVE_ROWS, Result, read_u32, take};

pub(super) const SIGNATURE: &[u8] = b"Rar!\x1a\x07\x00";
const LONG_BLOCK: u16 = 0x8000;
const LARGE: u16 = 0x0100;
const UNICODE: u16 = 0x0200;
const NAME_LIMIT: usize = 768;
const INVALID_NAME: &str = "Invalid RAR4 entry name";

// Header sizes include the seven-byte common prefix, but not the packed data.
// Never allocate based on a declared payload size or open an entry as a path.
pub(super) fn directory(mut data: &[u8]) -> Result<Content> {
    let mut entries = Vec::new();
    let mut truncated = true;
    for index in 0..MAX_ARCHIVE_ROWS * 4 {
        let expected = word(&mut data)?;
        let mut common = data;
        let kind = byte(&mut common)?;
        let flags = word(&mut common)?;
        let length = usize::from(word(&mut common)?);
        if length < 7 {
            return Err("Invalid RAR4 header size".into());
        }
        let header = take(&mut data, length - 2)?;
        let mut crc = flate2::Crc::new();
        crc.update(header);
        if crc.sum() as u16 != expected {
            return Err("Invalid RAR4 header CRC".into());
        }
        let mut fields = &header[5..];
        match kind {
            // Single volume, no embedded comments or encrypted headers.
            0x73 if index == 0 && flags & (LONG_BLOCK | 0x0183) == 0 => {
                take(&mut fields, 6)?;
            }
            0x74 | 0x7a if index > 0 && flags & LONG_BLOCK != 0 => {
                let entry = file(fields, flags, &mut data)?;
                if kind == 0x7a {
                    continue; // Service records are not files in the directory.
                }
                if entries.len() == MAX_ARCHIVE_ROWS {
                    break;
                }
                entries.push(entry);
            }
            0x7b if index > 0 && flags & (LONG_BLOCK | 0x0009) == 0 => {
                if flags & 2 != 0 {
                    read_u32(&mut fields)?; // Optional archive data CRC, not a file CRC.
                }
                if flags & 4 != 0 {
                    take(&mut fields, 7)?; // Recovery volume reserve.
                }
                truncated = false;
                break;
            }
            _ => return Err("Unsupported RAR4 header".into()),
        }
    }
    Ok(Content::Archive {
        entries,
        truncated,
        document: None,
    })
}

fn file(mut fields: &[u8], flags: u16, data: &mut &[u8]) -> Result<ArchiveEntry> {
    if flags & 0x000f != 0 {
        return Err("Split, encrypted or commented RAR4 entries are unsupported".into());
    }
    let mut packed = u64::from(read_u32(&mut fields)?);
    let mut bytes = u64::from(read_u32(&mut fields)?);
    byte(&mut fields)?; // Host OS.
    let crc = read_u32(&mut fields)?;
    take(&mut fields, 6)?; // Timestamp, extractor version and compression method.
    let length = usize::from(word(&mut fields)?);
    read_u32(&mut fields)?; // Attributes.
    if flags & LARGE != 0 {
        packed |= u64::from(read_u32(&mut fields)?) << 32;
        bytes |= u64::from(read_u32(&mut fields)?) << 32;
    } else if bytes == u64::from(u32::MAX) {
        return Err("Unknown RAR4 file size".into());
    }
    let raw = take(&mut fields, length)?;
    let mut name = decode_name(raw, flags & UNICODE != 0)?;
    if name.is_empty() || name.contains('\0') {
        return Err(INVALID_NAME.into());
    }
    let size = usize::try_from(packed).map_err(|_| "Invalid RAR4 packed size")?;
    take(data, size)?;
    let directory = flags & 0x00e0 == 0x00e0;
    if directory && !name.ends_with(['/', '\\']) {
        name.push('/');
    }
    Ok(ArchiveEntry {
        name,
        bytes,
        packed: Some(packed),
        crc: (!directory).then(|| format!("{crc:08x}")),
        sha256: None,
    })
}

fn byte(data: &mut &[u8]) -> Result<u8> {
    Ok(take(data, 1)?[0])
}

fn word(data: &mut &[u8]) -> Result<u16> {
    Ok(u16::from_le_bytes(take(data, 2)?.try_into().unwrap()))
}

// RAR4 can store a legacy byte name followed by a NUL and a delta-coded
// UTF-16 name. A run copies positions from the legacy name, not previous output.
fn decode_name(raw: &[u8], unicode: bool) -> Result<String> {
    let Some(split) = raw.iter().position(|&b| b == 0) else {
        let name = std::str::from_utf8(raw).map_err(|_| INVALID_NAME)?;
        return Ok(name.chars().take(NAME_LIMIT).collect());
    };
    if !unicode {
        return Err(INVALID_NAME.into());
    }
    let legacy = &raw[..split];
    let mut encoded = &raw[split + 1..];
    let high = u16::from(byte(&mut encoded)?) << 8;
    let mut units = Vec::new();
    while !encoded.is_empty() {
        let tags = byte(&mut encoded)?;
        for shift in [6, 4, 2, 0] {
            match (tags >> shift) & 3 {
                0 => units.push(u16::from(byte(&mut encoded)?)),
                1 => units.push(high | u16::from(byte(&mut encoded)?)),
                2 => units.push(word(&mut encoded)?),
                _ => {
                    let run = byte(&mut encoded)?;
                    let count = usize::from(run & 0x7f) + 2;
                    let (upper, delta) = if run & 0x80 == 0 {
                        (0, 0)
                    } else {
                        (high, byte(&mut encoded)?)
                    };
                    let start = units.len();
                    let source = legacy.get(start..start + count).ok_or(INVALID_NAME)?;
                    for b in source {
                        units.push(upper | u16::from(b.wrapping_add(delta)));
                    }
                }
            }
            if units.len() > NAME_LIMIT {
                return Err(INVALID_NAME.into());
            }
            if encoded.is_empty() {
                break;
            }
        }
    }
    String::from_utf16(&units).map_err(|_| INVALID_NAME.into())
}

#[cfg(test)]
mod tests {
    use super::*;

    // The CRC16 field (low half of CRC32) is stored little-endian, like HEAD_SIZE.
    const END: &[u8] = &[0xc4, 0x3d, 0x7b, 0, 0x40, 7, 0];

    #[test]
    fn end_header_matches_the_fixed_rar4_record() {
        let mut end = Vec::new();
        block(&mut end, 0x7b, 0x4000, &[]);
        assert_eq!(end, END);
        let mut data = start();
        end.swap(0, 1);
        data.extend_from_slice(&end);
        assert!(super::super::directory(&data).is_err());
    }

    fn block(data: &mut Vec<u8>, kind: u8, flags: u16, fields: &[u8]) {
        let mut header = vec![kind];
        header.extend_from_slice(&flags.to_le_bytes());
        header.extend_from_slice(&u16::try_from(fields.len() + 7).unwrap().to_le_bytes());
        header.extend_from_slice(fields);
        let mut crc = flate2::Crc::new();
        crc.update(&header);
        data.extend_from_slice(&(crc.sum() as u16).to_le_bytes());
        data.extend_from_slice(&header);
    }

    fn start() -> Vec<u8> {
        let mut data = SIGNATURE.to_vec();
        block(&mut data, 0x73, 0, &[0; 6]);
        data
    }

    fn add_file(data: &mut Vec<u8>, name: &[u8], flags: u16, packed: u32) {
        let mut fields = packed.to_le_bytes().to_vec();
        fields.extend_from_slice(&17u32.to_le_bytes());
        fields.push(2);
        fields.extend_from_slice(&0x1234abcd_u32.to_le_bytes());
        fields.extend_from_slice(&[0, 0, 0, 0, 29, 0x33]);
        fields.extend_from_slice(&u16::try_from(name.len()).unwrap().to_le_bytes());
        fields.extend_from_slice(&[0; 4]);
        if flags & LARGE != 0 {
            fields.extend_from_slice(&[0, 0, 0, 0, 1, 0, 0, 0]);
        }
        fields.extend_from_slice(name);
        block(data, 0x74, LONG_BLOCK | flags, &fields);
    }

    #[test]
    fn skips_payload_and_displays_rar4_names_as_data() {
        let mut data = start();
        add_file(&mut data, b"../x.html", LARGE, END.len() as u32);
        data.extend_from_slice(END); // Looks like an end header but is packed data.
        add_file(&mut data, b"?.txt\0\x4e\x70\x2d\x02", UNICODE, 0);
        data.extend_from_slice(END);
        let Content::Archive {
            entries, truncated, ..
        } = super::super::directory(&data).unwrap()
        else {
            panic!("expected RAR4 directory");
        };
        assert!(!truncated);
        assert_eq!(entries.len(), 2);
        assert_eq!(entries[0].name, "../x.html");
        assert_eq!(entries[0].packed, Some(7));
        assert_eq!(entries[0].bytes, (1u64 << 32) + 17);
        assert_eq!(entries[0].crc.as_deref(), Some("1234abcd"));
        assert_eq!(entries[1].name, "中.txt");
        for end in 0..data.len() {
            assert!(super::super::directory(&data[..end]).is_err());
        }
        data[SIGNATURE.len() + 13] ^= 1;
        assert!(super::super::directory(&data).is_err());
    }

    #[test]
    fn rejects_split_encrypted_and_malformed_records() {
        for flags in [1, 0x80] {
            let mut data = Vec::new();
            block(&mut data, 0x73, flags, &[0; 6]);
            data.extend_from_slice(END);
            assert!(directory(&data).is_err());
        }
        for (flags, size) in [(1, 0), (2, 0), (4, 0), (0, u32::MAX)] {
            let mut data = start();
            add_file(&mut data, b"a", flags, size);
            data.extend_from_slice(END);
            assert!(super::super::directory(&data).is_err());
        }
        assert!(decode_name(b"x\0\x00\xc0\x01", true).is_err());
        assert!(decode_name(b"x\0\x00\x80\x00\xd8", true).is_err());
        assert!(decode_name(b"x\0y", false).is_err());
    }

    #[test]
    fn caps_visible_rar4_entries() {
        let mut data = start();
        for _ in 0..=MAX_ARCHIVE_ROWS {
            add_file(&mut data, b"a", 0, 0);
        }
        data.extend_from_slice(END);
        let Content::Archive {
            entries, truncated, ..
        } = super::super::directory(&data).unwrap()
        else {
            panic!("expected bounded directory");
        };
        assert!(truncated);
        assert_eq!(entries.len(), MAX_ARCHIVE_ROWS);
    }
}
