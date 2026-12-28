use quick_xml::{
    Reader,
    escape::resolve_predefined_entity,
    events::{BytesStart, Event},
};
use serde::Serialize;

use super::{MAX_OUTPUT, MAX_TEXT, MAX_XML, Result};

const MAX_SECTIONS: usize = 32;
const MAX_ROWS: usize = 256;
const MAX_COLUMNS: usize = 32;
const MAX_ITEMS: usize = 4096;
const MAX_CELL_TEXT: usize = 4096;

#[derive(Serialize)]
pub(super) struct Preview {
    sections: Vec<Section>,
    truncated: bool,
}

#[derive(Serialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub(super) enum Section {
    Paragraphs {
        name: String,
        paragraphs: Vec<String>,
    },
    Table {
        name: String,
        columns: usize,
        rows: Vec<Row>,
    },
}

#[derive(Serialize)]
pub(super) struct Row {
    number: usize,
    cells: Vec<String>,
}

pub(super) struct Document<'a> {
    format: &'a str,
    sections: Vec<Section>,
    parts: Vec<(String, Vec<u8>)>,
    xml_left: u64,
    output: Budget,
}

struct Budget {
    bytes: usize,
    items: usize,
    truncated: bool,
}

impl Budget {
    fn new() -> Self {
        Self {
            bytes: MAX_OUTPUT,
            items: MAX_ITEMS,
            truncated: false,
        }
    }

    fn take(&mut self, text: &mut String) -> bool {
        if self.items == 0 || self.bytes == 0 {
            self.truncated = true;
            return false;
        }
        self.truncated |= truncate(text, self.bytes);
        self.bytes -= text.len();
        self.items -= 1;
        true
    }
}

impl<'a> Document<'a> {
    pub(super) fn new(format: &'a str) -> Self {
        Self {
            format,
            sections: Vec::new(),
            parts: Vec::new(),
            xml_left: MAX_TEXT as u64,
            output: Budget::new(),
        }
    }

    pub(super) fn wants(&mut self, name: &str, size: u64) -> bool {
        let selected = match self.format {
            "docx" => name == "word/document.xml",
            "xlsx" => {
                name == "xl/sharedStrings.xml" || part_number(name, "xl/worksheets/sheet").is_some()
            }
            "pptx" => part_number(name, "ppt/slides/slide").is_some(),
            "odt" | "ods" | "odp" => name == "content.xml",
            _ => false,
        };
        if !selected {
            return false;
        }
        let fits = size <= MAX_XML && size <= self.xml_left;
        self.output.truncated |= !fits;
        fits
    }

    pub(super) fn add(&mut self, name: String, xml: Vec<u8>) -> Result<()> {
        self.xml_left -= xml.len() as u64;
        if self.parts.len() > MAX_SECTIONS {
            self.output.truncated = true;
        } else if self.parts.iter().any(|(part, _)| part == &name) {
            return Err("Duplicate Office document section".into());
        } else {
            self.parts.push((name, xml));
        }
        Ok(())
    }

    pub(super) fn finish(mut self, archive_truncated: bool) -> Result<Option<Preview>> {
        if self.parts.is_empty() && !self.output.truncated {
            return Ok(None);
        }
        self.output.truncated |= archive_truncated;
        let shared = if let Some(index) = self
            .parts
            .iter()
            .position(|(name, _)| name == "xl/sharedStrings.xml")
        {
            let (_, xml) = self.parts.remove(index);
            let mut budget = Budget::new();
            let shared = paragraphs(&xml, &[b"si"], Some(b"t"), &mut budget)?;
            self.output.truncated |= budget.truncated;
            shared
        } else {
            Vec::new()
        };
        let prefix = if self.format == "xlsx" {
            "xl/worksheets/sheet"
        } else {
            "ppt/slides/slide"
        };
        self.parts
            .sort_by_key(|(name, _)| part_number(name, prefix));
        for (name, xml) in self.parts {
            match self.format {
                "xlsx" | "ods" => tables(
                    &xml,
                    name,
                    self.format == "ods",
                    &shared,
                    &mut self.sections,
                    &mut self.output,
                )?,
                _ => {
                    if self.sections.len() == MAX_SECTIONS {
                        self.output.truncated = true;
                        break;
                    }
                    let (tags, text_tag): (&[&[u8]], Option<&[u8]>) = match self.format {
                        "docx" => (&[b"w:p"], Some(b"w:t")),
                        "pptx" => (&[b"a:p"], Some(b"a:t")),
                        _ => (&[b"text:p", b"text:h"], None),
                    };
                    let paragraphs = paragraphs(&xml, tags, text_tag, &mut self.output)?;
                    self.sections.push(Section::Paragraphs { name, paragraphs });
                }
            }
        }
        Ok(Some(Preview {
            sections: self.sections,
            truncated: self.output.truncated,
        }))
    }
}

fn part_number(name: &str, prefix: &str) -> Option<u32> {
    name.strip_prefix(prefix)?
        .strip_suffix(".xml")?
        .parse()
        .ok()
}

fn truncate(text: &mut String, length: usize) -> bool {
    if text.len() <= length {
        return false;
    }
    text.truncate(text.floor_char_boundary(length));
    true
}

fn append(text: &mut String, value: &str, truncated: &mut bool) {
    let remaining = MAX_CELL_TEXT - text.len();
    let length = value.floor_char_boundary(value.len().min(remaining));
    text.push_str(&value[..length]);
    *truncated |= length < value.len();
}

fn xml_events(xml: &[u8], mut visit: impl FnMut(Event<'_>, usize) -> Result<()>) -> Result<()> {
    let mut reader = Reader::from_reader(xml);
    reader.config_mut().expand_empty_elements = true;
    let mut depth = 0usize;
    loop {
        let event = reader.read_event().map_err(|_| "Cannot parse Office XML")?;
        match event {
            Event::Start(_) => {
                depth += 1;
                if depth > 96 {
                    return Err("Office XML is nested too deeply".into());
                }
                visit(event, depth)?;
            }
            Event::End(_) => {
                visit(event, depth)?;
                depth = depth.checked_sub(1).ok_or("Invalid Office XML nesting")?;
            }
            Event::DocType(_) => return Err("Office XML declarations are unsupported".into()),
            Event::Eof if depth == 0 => return Ok(()),
            Event::Eof => return Err("Incomplete Office XML".into()),
            _ => visit(event, depth)?,
        }
    }
}

fn append_xml(text: &mut String, event: Event<'_>, truncated: &mut bool) -> Result<()> {
    match event {
        Event::Text(value) => append(
            text,
            &value.xml_content().map_err(|_| "Invalid Office text")?,
            truncated,
        ),
        Event::CData(value) => append(
            text,
            &value.decode().map_err(|_| "Invalid Office text")?,
            truncated,
        ),
        Event::GeneralRef(value) => {
            if let Some(value) = value
                .resolve_char_ref()
                .map_err(|_| "Invalid Office character reference")?
            {
                append(text, value.encode_utf8(&mut [0; 4]), truncated);
            } else {
                let name = value.decode().map_err(|_| "Invalid Office XML entity")?;
                append(
                    text,
                    resolve_predefined_entity(&name).ok_or("Unsupported Office XML entity")?,
                    truncated,
                );
            }
        }
        _ => {}
    }
    Ok(())
}

fn paragraphs(
    xml: &[u8],
    tags: &[&[u8]],
    text_tag: Option<&[u8]>,
    budget: &mut Budget,
) -> Result<Vec<String>> {
    let mut blocks = Vec::new();
    let mut text = String::new();
    let mut paragraph = None;
    let mut value = None;
    xml_events(xml, |event, depth| {
        match event {
            Event::Start(ref start) => {
                let qualified = start.name();
                let local = start.local_name();
                let tag = if text_tag == Some(b"t") {
                    local.as_ref()
                } else {
                    qualified.as_ref()
                };
                match tag {
                    tag if paragraph.is_none() && tags.contains(&tag) => paragraph = Some(depth),
                    tag if paragraph.is_some() && text_tag == Some(tag) => value = Some(depth),
                    b"w:tab" | b"text:tab" if paragraph.is_some() => {
                        append(&mut text, "\t", &mut budget.truncated)
                    }
                    b"w:br" | b"a:br" | b"text:line-break" if paragraph.is_some() => {
                        append(&mut text, "\n", &mut budget.truncated)
                    }
                    b"text:s" if paragraph.is_some() => {
                        append(&mut text, " ", &mut budget.truncated)
                    }
                    _ => {}
                }
            }
            Event::End(_) if paragraph == Some(depth) => {
                if budget.take(&mut text) {
                    blocks.push(std::mem::take(&mut text));
                }
                text.clear();
                paragraph = None;
            }
            Event::End(_) if value == Some(depth) => value = None,
            _ if paragraph.is_some() && (text_tag.is_none() || value.is_some()) => {
                append_xml(&mut text, event, &mut budget.truncated)?
            }
            _ => {}
        }
        Ok(())
    })?;
    Ok(blocks)
}

fn attribute(start: &BytesStart<'_>, name: &str) -> Result<Option<String>> {
    start
        .try_get_attribute(name)
        .map_err(|_| "Invalid Office XML attribute".into())
        .and_then(|item| {
            item.map(|item| {
                item.unescape_value()
                    .map(|value| value.into_owned())
                    .map_err(|_| "Invalid Office XML attribute".into())
            })
            .transpose()
        })
}

fn number(start: &BytesStart<'_>, name: &str) -> Result<Option<usize>> {
    Ok(attribute(start, name)?
        .and_then(|value| value.parse::<usize>().ok())
        .filter(|&value| value != 0))
}

fn xlsx_column(reference: &str) -> Option<usize> {
    let mut column = 0usize;
    for byte in reference.bytes().take_while(u8::is_ascii_uppercase) {
        column = column
            .checked_mul(26)?
            .checked_add(usize::from(byte - b'A' + 1))?;
    }
    column.checked_sub(1)
}

struct Sheet {
    name: String,
    depth: usize,
    columns: usize,
    rows: Vec<Row>,
    number: usize,
}

struct TableRow {
    depth: usize,
    repeat: usize,
    column: usize,
    cells: Vec<String>,
}

struct Cell {
    depth: usize,
    repeat: usize,
    shared: bool,
    text: String,
    fallback: String,
}

fn tables(
    xml: &[u8],
    name: String,
    ods: bool,
    shared: &[String],
    sections: &mut Vec<Section>,
    budget: &mut Budget,
) -> Result<()> {
    let mut sheet = (!ods).then(|| Sheet {
        name,
        depth: 0,
        columns: 0,
        rows: Vec::new(),
        number: 1,
    });
    let mut row: Option<TableRow> = None;
    let mut cell: Option<Cell> = None;
    let mut value = None;
    xml_events(xml, |event, depth| {
        match event {
            Event::Start(ref start) => {
                let qualified = start.name();
                let local = start.local_name();
                let tag = if ods {
                    qualified.as_ref()
                } else {
                    local.as_ref()
                };
                if ods && tag == b"table:table" && sheet.is_none() {
                    let mut name = attribute(start, "table:name")?.unwrap_or_default();
                    budget.truncated |= truncate(&mut name, 768);
                    sheet = Some(Sheet {
                        name,
                        depth,
                        columns: 0,
                        rows: Vec::new(),
                        number: 1,
                    });
                } else if let Some(sheet) = sheet.as_mut()
                    && tag
                        == if ods {
                            b"table:table-row".as_slice()
                        } else {
                            b"row"
                        }
                    && row.is_none()
                {
                    let repeat = if ods {
                        number(start, "table:number-rows-repeated")?.unwrap_or(1)
                    } else {
                        1
                    };
                    if !ods {
                        sheet.number = number(start, "r")?.unwrap_or(sheet.number);
                    }
                    row = Some(TableRow {
                        depth,
                        repeat,
                        column: 0,
                        cells: Vec::new(),
                    });
                } else if let Some(row) = row.as_mut()
                    && cell.is_none()
                    && depth == row.depth + 1
                    && if ods {
                        matches!(tag, b"table:table-cell" | b"table:covered-table-cell")
                    } else {
                        tag == b"c"
                    }
                {
                    let repeat = if ods {
                        number(start, "table:number-columns-repeated")?.unwrap_or(1)
                    } else {
                        1
                    };
                    if !ods
                        && let Some(column) =
                            attribute(start, "r")?.as_deref().and_then(xlsx_column)
                    {
                        row.column = column;
                    }
                    let fallback = if ods {
                        let mut fallback = String::new();
                        for attribute_name in [
                            "office:value",
                            "office:date-value",
                            "office:time-value",
                            "office:boolean-value",
                            "office:string-value",
                        ] {
                            if let Some(mut found) = attribute(start, attribute_name)? {
                                budget.truncated |= truncate(&mut found, MAX_CELL_TEXT);
                                fallback = found;
                                break;
                            }
                        }
                        fallback
                    } else {
                        String::new()
                    };
                    cell = Some(Cell {
                        depth,
                        repeat,
                        shared: !ods && attribute(start, "t")?.as_deref() == Some("s"),
                        text: String::new(),
                        fallback,
                    });
                } else if let Some(cell) = cell.as_mut() {
                    if (ods && tag == b"text:p") || (!ods && matches!(tag, b"v" | b"t")) {
                        if ods && !cell.text.is_empty() {
                            append(&mut cell.text, "\n", &mut budget.truncated);
                        }
                        value = Some(depth);
                    } else if ods && tag == b"text:s" && value.is_some() {
                        append(&mut cell.text, " ", &mut budget.truncated);
                    }
                }
            }
            Event::End(_) if value == Some(depth) => value = None,
            Event::End(_) if cell.as_ref().is_some_and(|cell| cell.depth == depth) => {
                let Cell {
                    repeat,
                    shared: lookup,
                    mut text,
                    fallback,
                    ..
                } = cell.take().unwrap();
                let row = row.as_mut().unwrap();
                if lookup {
                    if let Some(value) = text
                        .parse::<usize>()
                        .ok()
                        .and_then(|index| shared.get(index))
                    {
                        text.clone_from(value);
                    } else {
                        budget.truncated = true;
                        text.clear();
                    }
                } else if text.is_empty() {
                    text = fallback;
                }
                let end = row.column.saturating_add(repeat);
                if !text.is_empty() {
                    budget.truncated |= end > MAX_COLUMNS;
                    for column in row.column..end.min(MAX_COLUMNS) {
                        let mut text = text.clone();
                        if !budget.take(&mut text) {
                            break;
                        }
                        row.cells
                            .resize_with(row.cells.len().max(column + 1), String::new);
                        row.cells[column] = text;
                    }
                }
                row.column = end;
            }
            Event::End(_) if row.as_ref().is_some_and(|row| row.depth == depth) => {
                let TableRow { cells, repeat, .. } = row.take().unwrap();
                let sheet = sheet.as_mut().unwrap();
                sheet.columns = sheet.columns.max(cells.len());
                if !cells.is_empty() {
                    let available = MAX_ROWS - sheet.rows.len();
                    let count = repeat.min(available);
                    budget.truncated |= repeat > count;
                    for offset in 0..count {
                        let mut cells = cells.clone();
                        // The original row was charged when its cells were read.
                        if offset > 0
                            && !cells
                                .iter_mut()
                                .filter(|text| !text.is_empty())
                                .all(|text| budget.take(text))
                        {
                            break;
                        }
                        sheet.rows.push(Row {
                            number: sheet.number.saturating_add(offset),
                            cells,
                        });
                    }
                }
                sheet.number = sheet.number.saturating_add(repeat);
            }
            Event::End(_) if sheet.as_ref().is_some_and(|sheet| sheet.depth == depth) => {
                finish_table(sheet.take().unwrap(), sections, budget);
            }
            _ if let Some(cell) = cell.as_mut()
                && value.is_some() =>
            {
                append_xml(&mut cell.text, event, &mut budget.truncated)?
            }
            _ => {}
        }
        Ok(())
    })?;
    if let Some(sheet) = sheet {
        finish_table(sheet, sections, budget);
    }
    Ok(())
}

fn finish_table(sheet: Sheet, sections: &mut Vec<Section>, budget: &mut Budget) {
    if sections.len() == MAX_SECTIONS {
        budget.truncated = true;
    } else {
        sections.push(Section::Table {
            name: sheet.name,
            columns: sheet.columns,
            rows: sheet.rows,
        });
    }
}
