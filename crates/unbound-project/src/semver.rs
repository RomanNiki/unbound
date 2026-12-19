//! Version expressions of `versionDefines`: `1.2.3` (at least), `[1.0,2.0)`, `(,3.0]`, `[1.5]`.
use std::cmp::Ordering;

/// A package or Unity version reduced to comparable parts. Pre-release tags sort before the
/// release, as in semver; Unity's `6000.0.71f1` compares by its numbers and stage letter.
#[derive(Debug, Clone, Eq)]
pub struct Version {
    numbers: Vec<u64>,
    pre: Option<String>,
}

impl Version {
    pub fn parse(text: &str) -> Option<Self> {
        let text = text.trim();
        if text.is_empty() {
            return None;
        }
        let (core, pre) = match text.split_once('-') {
            Some((core, pre)) => (core, Some(pre.to_string())),
            None => (text, None),
        };
        let mut numbers = Vec::new();
        for part in core.split('.') {
            // `71f1` → 71, 'f' (as 102), 1: keeps Unity releases ordered.
            let digits: String = part.chars().take_while(char::is_ascii_digit).collect();
            numbers.push(digits.parse().ok()?);
            let rest = &part[digits.len()..];
            if let Some(stage) = rest.chars().next() {
                numbers.push(stage as u64);
                numbers.push(rest[1..].parse().unwrap_or(0));
            }
        }
        Some(Self { numbers, pre })
    }

    pub fn major(&self) -> u64 {
        self.numbers.first().copied().unwrap_or(0)
    }

    pub fn minor(&self) -> u64 {
        self.numbers.get(1).copied().unwrap_or(0)
    }

    pub fn patch(&self) -> u64 {
        self.numbers.get(2).copied().unwrap_or(0)
    }

    pub fn major_minor_string(&self) -> String {
        format!("{}.{}", self.major(), self.minor())
    }

    fn core_tuple(&self) -> (u64, u64, u64) {
        (self.major(), self.minor(), self.patch())
    }
}

impl PartialEq for Version {
    fn eq(&self, other: &Self) -> bool {
        self.cmp(other) == Ordering::Equal
    }
}

impl PartialOrd for Version {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

impl Ord for Version {
    fn cmp(&self, other: &Self) -> Ordering {
        let len = self.numbers.len().max(other.numbers.len());
        for i in 0..len {
            let a = self.numbers.get(i).copied().unwrap_or(0);
            let b = other.numbers.get(i).copied().unwrap_or(0);
            match a.cmp(&b) {
                Ordering::Equal => {}
                unequal => return unequal,
            }
        }
        match (&self.pre, &other.pre) {
            (None, None) => Ordering::Equal,
            (None, Some(_)) => Ordering::Greater,
            (Some(_), None) => Ordering::Less,
            (Some(a), Some(b)) => a.cmp(b),
        }
    }
}

/// Whether `version` satisfies a `versionDefines` expression. An empty expression matches any
/// version.
pub fn matches(expression: &str, version: &str) -> bool {
    let Some(version) = Version::parse(version) else {
        return false;
    };
    let expression = expression.trim();
    if expression.is_empty() {
        return true;
    }
    let first = expression.as_bytes()[0];
    if first != b'[' && first != b'(' {
        return Version::parse(expression).is_some_and(|min| version >= min);
    }
    let last = expression.as_bytes()[expression.len() - 1];
    let inner = &expression[1..expression.len() - 1];
    let (low, high) = match inner.split_once(',') {
        Some((low, high)) => (low.trim(), high.trim()),
        None => (inner.trim(), inner.trim()),
    };
    if let Some(low) = Version::parse(low) {
        let ok = if first == b'[' {
            version >= low
        } else {
            version > low
        };
        if !ok {
            return false;
        }
    }
    if let Some(high) = Version::parse(high) {
        let ok = if last == b']' {
            version <= high
        } else {
            version < high
        };
        if !ok {
            return false;
        }
    }
    true
}

/// Whether `version` satisfies a semver range expression such as `>=2.0.0 <3.0.0`,
/// `>=1.0.0 <2.0.0 || >=2.0.0 <3.0.0`, `^2.1.0`, `~2.1.0`, `2.x`, or a Unity bracket interval
/// `[2.0.0,3.0.0)`. Returns `false` for empty or malformed ranges.
pub fn matches_range(range: &str, version: &str) -> bool {
    let Some(parsed) = Version::parse(version) else {
        return false;
    };
    let range = range.trim();
    if range.is_empty() {
        return false;
    }
    range
        .split("||")
        .any(|branch| matches_range_branch(branch.trim(), &parsed, version))
}

fn matches_range_branch(branch: &str, version: &Version, raw_version: &str) -> bool {
    if branch.is_empty() {
        return false;
    }
    let bytes = branch.as_bytes();
    if (bytes[0] == b'[' || bytes[0] == b'(')
        && (bytes[bytes.len() - 1] == b']' || bytes[bytes.len() - 1] == b')')
    {
        return matches(branch, raw_version);
    }
    // Tokenize comparators: operators (`>=`, `<=`, `>`, `<`, `=`, `^`, `~`) may be attached to
    // their version or separated by whitespace; commas also separate comparators.
    let mut tokens: Vec<&str> = Vec::new();
    for part in branch.split(|c: char| c.is_whitespace() || c == ',') {
        let part = part.trim();
        if !part.is_empty() {
            tokens.push(part);
        }
    }
    if tokens.is_empty() {
        return false;
    }
    let mut i = 0;
    while i < tokens.len() {
        let tok = tokens[i];
        let (op, ver_str) = if let Some(rest) = tok.strip_prefix(">=") {
            (">=", rest)
        } else if let Some(rest) = tok.strip_prefix("<=") {
            ("<=", rest)
        } else if let Some(rest) = tok.strip_prefix('>') {
            (">", rest)
        } else if let Some(rest) = tok.strip_prefix('<') {
            ("<", rest)
        } else if let Some(rest) = tok.strip_prefix('=') {
            ("=", rest)
        } else if let Some(rest) = tok.strip_prefix('^') {
            ("^", rest)
        } else if let Some(rest) = tok.strip_prefix('~') {
            ("~", rest)
        } else {
            ("", tok)
        };
        let ver_str = if ver_str.is_empty() {
            i += 1;
            let Some(&next) = tokens.get(i) else {
                return false;
            };
            next
        } else {
            ver_str
        };
        if !matches_comparator(op, ver_str, version) {
            return false;
        }
        i += 1;
    }
    true
}

fn matches_comparator(op: &str, ver_str: &str, version: &Version) -> bool {
    if op.is_empty() && matches!(ver_str, "*" | "x" | "X") {
        return true;
    }
    // Wildcards like `2.x`, `2.*`, `2.1.x` (only with bare/equality operator).
    if (op.is_empty() || op == "=") && ver_str.split('.').any(|p| matches!(p, "*" | "x" | "X")) {
        let parts: Vec<&str> = ver_str.split('.').collect();
        if parts.is_empty() || parts.len() > 3 {
            return false;
        }
        let Ok(major) = parts[0].parse::<u64>() else {
            return false;
        };
        if version.major() != major {
            return false;
        }
        if let Some(&minor_part) = parts.get(1) {
            let minor_wild = matches!(minor_part, "*" | "x" | "X");
            if minor_wild {
                if let Some(&patch_part) = parts.get(2)
                    && !matches!(patch_part, "*" | "x" | "X")
                {
                    return false;
                }
            } else {
                let Ok(minor) = minor_part.parse::<u64>() else {
                    return false;
                };
                if version.minor() != minor {
                    return false;
                }
            }
        }
        return true;
    }
    let Some(bound) = Version::parse(ver_str) else {
        return false;
    };
    match op {
        ">=" => version >= &bound,
        "<=" => version <= &bound,
        ">" => version > &bound,
        "<" => {
            if bound.pre.is_none()
                && version.pre.is_some()
                && version.core_tuple() == bound.core_tuple()
            {
                return false;
            }
            version < &bound
        }
        "=" | "" => version == &bound,
        "^" => {
            if version < &bound {
                return false;
            }
            let upper = if bound.major() > 0 {
                Version {
                    numbers: vec![bound.major() + 1, 0, 0],
                    pre: None,
                }
            } else if bound.minor() > 0 {
                Version {
                    numbers: vec![0, bound.minor() + 1, 0],
                    pre: None,
                }
            } else {
                Version {
                    numbers: vec![0, 0, bound.patch() + 1],
                    pre: None,
                }
            };
            if version.pre.is_some() && version.core_tuple() == upper.core_tuple() {
                return false;
            }
            version < &upper
        }
        "~" => {
            if version < &bound {
                return false;
            }
            let upper = if bound.numbers.len() <= 1 {
                Version {
                    numbers: vec![bound.major() + 1, 0, 0],
                    pre: None,
                }
            } else {
                Version {
                    numbers: vec![bound.major(), bound.minor() + 1, 0],
                    pre: None,
                }
            };
            if version.pre.is_some() && version.core_tuple() == upper.core_tuple() {
                return false;
            }
            version < &upper
        }
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::{matches, matches_range};

    #[test]
    fn expressions() {
        assert!(matches("1.0.0", "1.2.0"));
        assert!(!matches("1.3.0", "1.2.0"));
        assert!(matches("[1.0,2.0)", "1.9.9"));
        assert!(!matches("[1.0,2.0)", "2.0.0"));
        assert!(matches("(,2.0]", "2.0.0"));
        assert!(matches("1.0.0-pre", "1.0.0"));
        assert!(!matches("1.0.0", "1.0.0-preview.3"));
        assert!(matches("2021.2", "6000.0.71f1"));
        assert!(matches("6000.0.0f1", "6000.0.71f1"));
        assert!(matches("", "1.0.0"));
    }

    #[test]
    fn semver_ranges() {
        assert!(matches_range(">=2.0.0 <3.0.0", "2.0.0"));
        assert!(matches_range(">=2.0.0 <3.0.0", "2.9.4"));
        assert!(!matches_range(">=2.0.0 <3.0.0", "1.24.0"));
        assert!(!matches_range(">=2.0.0 <3.0.0", "3.0.0"));
        assert!(!matches_range(">=2.0.0 <3.0.0", "3.0.0-pre.1"));
        assert!(matches_range(">= 1.24.0, < 2.0.0", "1.24.5"));
        assert!(matches_range(">=1.0.0 <2.0.0 || >=2.5.0 <3.0.0", "2.7.6"));
        assert!(!matches_range(">=1.0.0 <2.0.0 || >=2.5.0 <3.0.0", "2.1.0"));
        assert!(matches_range("^2.1.0", "2.9.0"));
        assert!(!matches_range("^2.1.0", "3.0.0"));
        assert!(matches_range("~2.1.0", "2.1.9"));
        assert!(!matches_range("~2.1.0", "2.2.0"));
        assert!(matches_range("2.x", "2.7.6"));
        assert!(matches_range("2.x.x", "2.7.6"));
        assert!(!matches_range("2.x.5", "2.7.0"));
        assert!(!matches_range("2.x", "1.24.0"));
        assert!(matches_range("=2.0", "2.0.0"));
        assert!(matches_range("2.0", "2.0.0"));
        assert!(matches_range("[2.0.0,3.0.0)", "2.7.6"));
        assert!(!matches_range("", "2.0.0"));
        assert!(!matches_range(">=", "2.0.0"));
    }
}
