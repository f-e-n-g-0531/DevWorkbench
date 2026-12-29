use serde::Serialize;

use super::{
    Kind, MAX_STATUS, Result, SvnStatus, Workbench, legacy_private_path, relative_path,
    svn_status_path,
};

#[derive(Serialize)]
pub struct SvnChangelist {
    pub(super) name: String,
    pub(super) paths: Vec<String>,
}

impl Workbench {
    pub fn svn_changelists(&self, id: &str) -> Result<Vec<SvnChangelist>> {
        let repo = self.repository(id)?;
        if repo.item.kind != Kind::Svn {
            return Err("Choose an SVN working copy".into());
        }
        // Verbose status includes unchanged members. Keep this local and separate
        // from the ordinary status refresh, which only needs changed paths.
        let raw = self.svn(
            &repo,
            &[
                "status",
                "--xml",
                "--verbose",
                "--ignore-externals",
                "--",
                ".",
            ],
            MAX_STATUS,
        )?;
        let lists = parse_lists(&raw)?;
        self.repository(id)?;
        Ok(lists)
    }
}

fn parse_lists(raw: &[u8]) -> Result<Vec<SvnChangelist>> {
    let status: SvnStatus = quick_xml::de::from_reader(raw).map_err(|_| "Invalid SVN status")?;
    let mut lists = Vec::new();
    for group in status.changelists {
        let name = group
            .name
            .filter(|s| !s.is_empty() && !s.chars().any(char::is_control))
            .ok_or("Invalid SVN changelist name")?;
        let mut paths = Vec::new();
        for entry in group.entries {
            let path = svn_status_path(entry.path);
            if legacy_private_path(&path)
                || entry.status.file_external
                || matches!(
                    entry.status.item.as_str(),
                    "external" | "ignored" | "unversioned"
                )
            {
                continue;
            }
            relative_path(&path)?;
            paths.push(path);
        }
        if !paths.is_empty() {
            paths.sort_unstable();
            lists.push(SvnChangelist { name, paths });
        }
    }
    lists.sort_unstable_by(|a, b| a.name.cmp(&b.name));
    Ok(lists)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::repository::svn_changes;

    #[test]
    fn browse_clean_members_without_treating_them_as_changes() {
        let xml = r#"<status><target path="."/>
            <changelist name="Review &amp; verify">
              <entry path="./z.txt"><wc-status item="normal" props="none"/></entry>
              <entry path="a@.txt"><wc-status item="normal" props="modified"/></entry>
              <entry path="b.txt"><wc-status item="normal" props="normal" tree-conflicted="true"/></entry>
            </changelist></status>"#;
        let lists = parse_lists(xml.as_bytes()).unwrap();
        assert_eq!(lists.len(), 1);
        assert_eq!(lists[0].name, "Review & verify");
        assert_eq!(lists[0].paths, ["a@.txt", "b.txt", "z.txt"]);
        let changes = svn_changes(xml, false).unwrap();
        assert_eq!(changes.len(), 2);
        assert_eq!(changes[0].worktree, "modified");
        assert!(changes[1].conflicted);
        assert_eq!(svn_changes(xml, true).unwrap().len(), 3);
    }

    #[test]
    fn omit_private_and_external_members_and_reject_escape() {
        let xml = r#"<status><changelist name="A">
            <entry path=".devworkbench/old"><wc-status item="normal" props="none"/></entry>
            <entry path="other"><wc-status item="external" props="none"/></entry>
            </changelist></status>"#;
        assert!(parse_lists(xml.as_bytes()).unwrap().is_empty());
        assert!(parse_lists(xml.replace(".devworkbench", "..").as_bytes()).is_err());
    }
}
