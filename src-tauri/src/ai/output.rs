use std::collections::{HashMap, HashSet};

use serde::{Deserialize, Serialize};

use crate::workspace::Result;

const MAX_ITEMS: usize = 100;
const MAX_FIELD_BYTES: usize = 8192;

#[derive(Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "camelCase")]
pub(super) enum BatchOutput {
    Review(ReviewOutput),
    Report(ReportOutput),
}

#[derive(Serialize, Deserialize, Default)]
#[serde(deny_unknown_fields)]
pub(super) struct ReviewOutput {
    findings: Vec<Finding>,
}

#[derive(Serialize, Deserialize, PartialEq, Eq, Hash, Clone)]
#[serde(deny_unknown_fields)]
struct Finding {
    severity: Severity,
    title: String,
    path: String,
    line: Option<u32>,
    explanation: String,
    suggestion: String,
}

#[derive(Serialize, Deserialize, Copy, Clone, PartialEq, Eq, Hash, PartialOrd, Ord)]
#[serde(rename_all = "camelCase")]
enum Severity {
    Critical,
    High,
    Medium,
    Low,
    Info,
}

impl Severity {
    fn label(self) -> &'static str {
        match self {
            Self::Critical => "Critical",
            Self::High => "High",
            Self::Medium => "Medium",
            Self::Low => "Low",
            Self::Info => "Info",
        }
    }
}

#[derive(Serialize, Deserialize, Default)]
#[serde(deny_unknown_fields)]
pub(super) struct ReportOutput {
    scope: Vec<String>,
    modules: Vec<Module>,
    qa: Vec<String>,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Module {
    name: String,
    changes: Vec<String>,
}

impl BatchOutput {
    pub(super) fn parse(text: &str, report: bool) -> Result<Self> {
        let text = text.trim();
        let text = text
            .strip_prefix("```json")
            .and_then(|text| text.strip_suffix("```"))
            .map_or(text, str::trim);
        let invalid = "AI response does not match the requested JSON structure";
        if report {
            let value: ReportOutput = serde_json::from_str(text).map_err(|_| invalid)?;
            if value.scope.is_empty()
                || !valid_list(&value.scope)
                || !valid_list(&value.qa)
                || value.modules.len() > MAX_ITEMS
                || value.modules.iter().any(|module| {
                    !valid_field(&module.name)
                        || module.changes.is_empty()
                        || !valid_list(&module.changes)
                })
            {
                return Err("AI report contains invalid or oversized fields".into());
            }
            Ok(Self::Report(value))
        } else {
            let value: ReviewOutput = serde_json::from_str(text).map_err(|_| invalid)?;
            if value.findings.len() > MAX_ITEMS
                || value.findings.iter().any(|finding| {
                    finding.line == Some(0)
                        || ![
                            &finding.title,
                            &finding.path,
                            &finding.explanation,
                            &finding.suggestion,
                        ]
                        .into_iter()
                        .all(|field| valid_field(field))
                })
            {
                return Err("AI review contains invalid or oversized findings".into());
            }
            Ok(Self::Review(value))
        }
    }

    pub(super) fn aggregate(batches: Vec<Self>, report: bool) -> Result<Option<Self>> {
        if batches.is_empty() {
            return Ok(None);
        }
        if report {
            let mut merged = ReportOutput::default();
            let mut scope = HashSet::new();
            let mut qa = HashSet::new();
            let mut modules = HashMap::new();
            let mut changes = HashSet::new();
            for batch in batches {
                let Self::Report(batch) = batch else {
                    return Err("Stored AI output type does not match the result".into());
                };
                merged.scope.extend(
                    batch
                        .scope
                        .into_iter()
                        .filter(|item| scope.insert(item.clone())),
                );
                merged
                    .qa
                    .extend(batch.qa.into_iter().filter(|item| qa.insert(item.clone())));
                for module in batch.modules {
                    let index = *modules.entry(module.name.clone()).or_insert_with(|| {
                        let index = merged.modules.len();
                        merged.modules.push(Module {
                            name: module.name,
                            changes: Vec::new(),
                        });
                        index
                    });
                    merged.modules[index].changes.extend(
                        module
                            .changes
                            .into_iter()
                            .filter(|change| changes.insert((index, change.clone()))),
                    );
                }
            }
            Ok(Some(Self::Report(merged)))
        } else {
            let mut merged = ReviewOutput::default();
            let mut unique = HashSet::new();
            for batch in batches {
                let Self::Review(batch) = batch else {
                    return Err("Stored AI output type does not match the result".into());
                };
                merged.findings.extend(
                    batch
                        .findings
                        .into_iter()
                        .filter(|item| unique.insert(item.clone())),
                );
            }
            merged.findings.sort_by_key(|finding| finding.severity);
            Ok(Some(Self::Review(merged)))
        }
    }

    pub(super) fn markdown(&self) -> String {
        let mut text = String::new();
        match self {
            Self::Review(review) => {
                text.push_str("# Code review\n");
                if review.findings.is_empty() {
                    text.push_str("\nNo findings reported.\n");
                }
                for finding in &review.findings {
                    let line = finding
                        .line
                        .map_or_else(String::new, |line| format!(":{line}"));
                    text.push_str(&format!(
                        "\n## {} · {}\n\n**Location:** {}{line}\n\n{}\n\n**Suggested correction:** {}\n",
                        finding.severity.label(), escape(&finding.title), escape(&finding.path),
                        escape(&finding.explanation), escape(&finding.suggestion)
                    ));
                }
            }
            Self::Report(report) => {
                text.push_str("# Code report\n\n## Comparison scope\n\n");
                list(&mut text, &report.scope);
                text.push_str("\n## Changes by module\n");
                for module in &report.modules {
                    text.push_str(&format!("\n### {}\n\n", escape(&module.name)));
                    list(&mut text, &module.changes);
                }
                text.push_str("\n## QA scenarios\n\n");
                list(&mut text, &report.qa);
            }
        }
        text
    }
}

fn valid_field(field: &str) -> bool {
    !field.trim().is_empty()
        && field.len() <= MAX_FIELD_BYTES
        && !field
            .chars()
            .any(|character| character.is_control() && !matches!(character, '\t' | '\r' | '\n'))
}

fn valid_list(items: &[String]) -> bool {
    items.len() <= MAX_ITEMS && items.iter().all(|item| valid_field(item))
}

fn list(text: &mut String, items: &[String]) {
    for item in items {
        text.push_str(&format!("- {}\n", escape(item)));
    }
}

fn escape(field: &str) -> String {
    let mut text = String::new();
    for character in field
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .chars()
    {
        match character {
            '&' => text.push_str("&amp;"),
            '<' => text.push_str("&lt;"),
            '>' => text.push_str("&gt;"),
            '\\' | '`' | '*' | '_' | '[' | ']' | '(' | ')' | '#' | '!' | '|' | '~' | '-' | '+'
            | '.' => {
                text.push('\\');
                text.push(character);
            }
            character => text.push(character),
        }
    }
    text
}
