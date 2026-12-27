use crate::workspace::Result;

// Line IDs are one-based positions in the exact Git diff reviewed by the user.
pub(crate) fn select_lines(raw: &[u8], selected: &[usize], reverse: bool) -> Result<Vec<u8>> {
    if selected.is_empty() || selected.len() > 256 || selected.windows(2).any(|p| p[0] >= p[1]) {
        return Err("Select up to 256 distinct changed lines in order".into());
    }
    std::str::from_utf8(raw).map_err(|_| "Line selection requires a UTF-8 Git patch")?;
    let lines: Vec<_> = raw.split_inclusive(|byte| *byte == b'\n').collect();
    let [file, index, old, new, hunks @ ..] = lines.as_slice() else {
        return Err("Expected a Git text patch for an existing file".into());
    };
    if !file.starts_with(b"diff --git ")
        || !index.starts_with(b"index ")
        || !(old.starts_with(b"--- a/") || old.starts_with(b"--- \"a/"))
        || !(new.starts_with(b"+++ b/") || new.starts_with(b"+++ \"b/"))
    {
        return Err("Expected a Git text patch for an existing file".into());
    }
    let mut result = [*file, *old, *new].concat();
    let mut offset = 4;
    let mut delta = 0;
    let mut selected_count = 0;
    // The first hunk starts at line 5. Every subsequent slice from split starts
    // after a header, so split at the next header explicitly to retain it.
    let mut remainder = hunks;
    while let [header, body @ ..] = remainder {
        let end = body
            .iter()
            .position(|line| line.starts_with(b"@@ -"))
            .unwrap_or(body.len());
        let (source_start, source_count) = source_range(header, reverse)?;
        let mut patch = Vec::new();
        let (mut before, mut after) = (0_i64, 0_i64);
        let previous_count = selected_count;
        for (position, line) in body[..end].iter().enumerate() {
            let selected_line = selected.binary_search(&(offset + position + 2)).is_ok();
            let direction = match (line.first(), reverse) {
                (Some(b'-'), false) | (Some(b'+'), true) => b'-',
                (Some(b'+'), false) | (Some(b'-'), true) => b'+',
                (Some(b' '), _) => b' ',
                (Some(b'\\'), _) => continue,
                _ => return Err("Unexpected content in Git text patch".into()),
            };
            let marker = match (direction, selected_line) {
                (b'-' | b'+', true) => {
                    selected_count += 1;
                    direction
                }
                (b' ', _) | (b'-', false) => b' ',
                _ => continue,
            };
            before += i64::from(marker != b'+');
            after += i64::from(marker != b'-');
            patch.push(marker);
            patch.extend_from_slice(&line[1..]);
        }
        if selected_count != previous_count {
            if before != source_count {
                return Err("The Git patch hunk does not match its header".into());
            }
            if body[..end].iter().any(|line| line.starts_with(b"\\")) {
                return Err("Select the whole hunk for changes without a final newline".into());
            }
            let start = source_start + i64::from(before == 0);
            let target_start = start + delta - i64::from(after == 0);
            result.extend_from_slice(
                format!("@@ -{source_start},{before} +{target_start},{after} @@\n").as_bytes(),
            );
            result.extend_from_slice(&patch);
            delta += after - before;
        }
        offset += end + 1;
        remainder = &body[end..];
    }
    if selected_count != selected.len() {
        return Err("The selected diff lines no longer exist".into());
    }
    Ok(result)
}

fn source_range(header: &[u8], reverse: bool) -> Result<(i64, i64)> {
    let header = std::str::from_utf8(header).map_err(|_| "Invalid diff hunk header")?;
    let range = header
        .strip_prefix("@@ -")
        .and_then(|header| header.split_once(" +"))
        .and_then(|(old, rest)| Some((old, rest.split_once(" @@")?.0)))
        .map(|(old, new)| if reverse { new } else { old })
        .ok_or("Invalid diff hunk header")?;
    let (start, count) = range.split_once(',').unwrap_or((range, "1"));
    let start: u32 = start.parse().map_err(|_| "Invalid diff hunk line")?;
    let count: u32 = count.parse().map_err(|_| "Invalid diff hunk count")?;
    Ok((start.into(), count.into()))
}
