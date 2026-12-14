//! A reader for the YAML subset Unity writes: block mappings and sequences (sequence items at the
//! indentation of their key), flow collections that may wrap over lines, plain, single- and
//! double-quoted scalars folded over lines, and block scalars.
use crate::value::{Map, Value};
use anyhow::{Result, bail};

#[derive(Clone, Copy)]
struct Line<'a> {
    indent: usize,
    text: &'a str,
    number: usize,
    comment: bool,
}

impl Line<'_> {
    fn is_blank(&self) -> bool {
        self.text.is_empty()
    }

    fn is_seq_item(&self) -> bool {
        self.text == "-" || self.text.starts_with("- ")
    }

    fn is_document_marker(&self) -> bool {
        self.indent == 0
            && (self.text == "---"
                || self.text.starts_with("--- ")
                || self.text.starts_with("---\t")
                || tag_manager_header(self.text).is_some())
    }

    fn is_document_end(&self) -> bool {
        self.indent == 0
            && match self.text.strip_prefix("...") {
                Some("") => true,
                Some(rest) => {
                    let after_ws = rest.trim_start_matches([' ', '\t']);
                    after_ws.len() < rest.len()
                        && (after_ws.is_empty() || after_ws.starts_with('#'))
                }
                None => false,
            }
    }
}

/// Unity recognizes a serialized class and object ID at the start of a tagged header.
pub(crate) fn tag_manager_header(text: &str) -> Option<(i32, i64)> {
    let space = |c: char| c.is_ascii_whitespace();
    let class = text
        .strip_prefix("---")?
        .trim_start_matches(space)
        .strip_prefix("!u!")?;
    let (class, rest) = decimal_prefix(class.trim_start_matches(space))?;
    let file = rest.trim_start_matches(space).strip_prefix('&')?;
    let (file, _) = decimal_prefix(file.trim_start_matches(space))?;
    Some((
        class.parse().unwrap_or_default(),
        file.parse().unwrap_or_default(),
    ))
}

pub(crate) fn decimal_prefix(text: &str) -> Option<(&str, &str)> {
    let sign = usize::from(text.starts_with(['+', '-']));
    let digits = text.as_bytes()[sign..]
        .iter()
        .take_while(|byte| byte.is_ascii_digit())
        .count();
    (digits != 0).then(|| text.split_at(sign + digits))
}

enum TabbedBlockEnd {
    NextLine,
    EmptySlot,
    OutdentedItem,
}

#[derive(PartialEq, Eq)]
enum CompactField {
    Literal,
    Structured,
    EndsBody,
}

#[derive(Clone, Copy)]
enum SequenceKind {
    Generic,
    Names,
    RenderingLayers,
    SortingLayers,
}

pub(crate) struct Parser<'a> {
    lines: Vec<Line<'a>>,
    pos: usize,
    tag_manager_lines: Option<Vec<&'a str>>,
}

impl<'a> Parser<'a> {
    pub(crate) fn new(text: &'a str, first_line: usize, tag_manager_strings: bool) -> Self {
        let mut tag_manager_lines = tag_manager_strings.then(Vec::new);
        let lines = text
            .split('\n')
            .enumerate()
            .filter_map(|(i, raw)| {
                let raw = raw.strip_suffix('\r').unwrap_or(raw);
                if let Some(lines) = &mut tag_manager_lines {
                    lines.push(raw);
                }
                let trimmed = raw.trim_start_matches(' ');
                let comment = trimmed.starts_with('#');
                if !tag_manager_strings && comment {
                    return None;
                }
                let text = trimmed.trim_end();
                Some(Line {
                    indent: raw.len() - trimmed.len(),
                    text,
                    number: first_line + i,
                    comment,
                })
            })
            .collect();
        Self {
            lines,
            pos: 0,
            tag_manager_lines,
        }
    }

    fn peek_content(&mut self) -> Option<Line<'a>> {
        while let Some(line) = self.lines.get(self.pos) {
            if !line.is_blank() && !line.comment {
                return Some(*line);
            }
            self.pos += 1;
        }
        None
    }

    pub(crate) fn next_document_header(&mut self) -> Option<(&'a str, usize)> {
        while let Some(line) = self.lines.get(self.pos) {
            self.pos += 1;
            if line.is_document_marker() {
                return Some((line.text, line.number + 1));
            }
        }
        None
    }

    pub(crate) fn at_tag_manager_body(&mut self) -> bool {
        self.peek_content()
            .is_some_and(|line| line.indent == 0 && line.text == "TagManager:")
    }

    pub(crate) fn parse_tag_manager_body(&mut self) -> Result<Value> {
        // The root has already been recognized. Once its body ends, only another object
        // header can start a new settings body.
        self.pos += 1;
        self.parse_block(1)
    }

    /// The block at `min_indent` or deeper; `Null` when there is none.
    pub(crate) fn parse_block(&mut self, min_indent: usize) -> Result<Value> {
        let Some(line) = self.peek_content() else {
            return Ok(Value::Null);
        };
        if line.indent < min_indent || line.is_document_end() {
            return Ok(Value::Null);
        }
        if line.text.starts_with('{') || line.text.starts_with('[') {
            // A flow collection standing alone (a document that is just `{...}`).
            self.pos += 1;
            return self.parse_inline(line.text, line.indent.saturating_sub(1), line.number, None);
        }
        if line.is_seq_item() {
            self.parse_seq(line.indent, SequenceKind::Generic)
        } else {
            self.parse_map(line.indent)
        }
    }

    fn parse_map(&mut self, indent: usize) -> Result<Value> {
        let mut map = Map::default();
        while let Some(line) = self.peek_content() {
            if line.is_document_end()
                || (self.tag_manager_lines.is_some() && line.is_document_marker())
            {
                break;
            }
            if line.indent != indent || line.is_seq_item() {
                if line.indent > indent {
                    bail!("line {}: unexpected indentation", line.number + 1);
                }
                break;
            }
            let physical = self.tag_manager_lines.as_ref().map(|lines| lines[self.pos]);
            let entry = if physical.is_some() {
                line.text.trim_start_matches([' ', '\t'])
            } else {
                line.text
            };
            let Some((key, raw_value)) = split_key(entry, physical.is_some()) else {
                bail!(
                    "line {}: expected `key:` in `{}`",
                    line.number + 1,
                    line.text
                );
            };
            self.pos += 1;
            let tag_list = physical.is_some() && is_tag_manager_list(&key);
            // The decoded key can differ from the spelling on disk. Inspect the byte after
            // the physical separator, where a trailing tab is still present.
            let value_start = line.indent + line.text.len() - raw_value.len();
            let tabbed_list = tag_list
                && physical.and_then(|raw| raw.as_bytes().get(value_start)) == Some(&b'\t');
            let rest = raw_value.trim_start();
            if tag_list
                && (tabbed_list || rest.is_empty())
                && self.discard_body_at_list_comment(indent)
            {
                map.0.push((key, Value::Seq(Vec::new())));
                break;
            }
            let value = if tabbed_list {
                // A tab after the key discards an inline value and any following list body.
                while let Some(next) = self.peek_content() {
                    if next.indent < indent || (next.indent == indent && !next.is_seq_item()) {
                        break;
                    }
                    self.pos += 1;
                }
                Value::Seq(Vec::new())
            } else if rest.is_empty() {
                match self.peek_content() {
                    Some(next) if next.indent >= indent && next.is_seq_item() => {
                        let kind = match key.as_str() {
                            _ if !tag_list => SequenceKind::Generic,
                            "m_RenderingLayers" => SequenceKind::RenderingLayers,
                            "m_SortingLayers" => SequenceKind::SortingLayers,
                            _ => SequenceKind::Names,
                        };
                        self.parse_seq(next.indent, kind)?
                    }
                    Some(next) if next.indent > indent => self.parse_block(next.indent)?,
                    _ => Value::Null,
                }
            } else {
                self.parse_inline(rest, indent, line.number, None)?
            };
            map.0.push((key, value));
        }
        map.0.shrink_to_fit();
        Ok(Value::Map(map))
    }

    fn discard_body_at_list_comment(&mut self, indent: usize) -> bool {
        let comment = self.lines[self.pos..]
            .iter()
            .find(|next| !next.is_blank())
            .is_some_and(|next| next.indent == indent && next.comment);
        if !comment
            || !self
                .peek_content()
                .is_some_and(|next| next.indent == indent && next.is_seq_item())
        {
            return false;
        }
        self.discard_body_lines(indent);
        true
    }

    fn discard_body_lines(&mut self, indent: usize) {
        // Leave the next document available to the enclosing reader.
        while self
            .lines
            .get(self.pos)
            .is_some_and(|next| next.is_blank() || next.comment || next.indent >= indent)
        {
            self.pos += 1;
        }
    }

    fn discard_tag_manager_body(&mut self) {
        // Keep the next document marker available to the enclosing reader.
        while self
            .lines
            .get(self.pos)
            .is_some_and(|line| !line.is_document_marker())
        {
            self.pos += 1;
        }
    }

    fn parse_seq(&mut self, indent: usize, kind: SequenceKind) -> Result<Value> {
        let mut items = Vec::new();
        let mut resumed_indent = None;
        while let Some(line) = self.peek_content() {
            if !line.is_seq_item() {
                break;
            }
            if line.indent == indent {
                resumed_indent = None;
            } else if resumed_indent != Some(line.indent) {
                break;
            }
            let content = line.text[1..].trim_start_matches(' ');
            let column = line.indent + (line.text.len() - content.len());
            let compact_item = content == "-" || content.starts_with("- ");
            if matches!(kind, SequenceKind::Names | SequenceKind::RenderingLayers)
                && content.is_empty()
                && self
                    .tag_manager_lines
                    .as_ref()
                    .is_some_and(|lines| &lines[self.pos][line.indent..] == "-")
            {
                self.discard_tag_manager_body();
                break;
            }
            if content.starts_with(['|', '>'])
                && let Some((mut slots, terminal)) = self
                    .tag_manager_lines
                    .as_ref()
                    .and_then(|physical| tabbed_block_header(&physical[self.pos][column..]))
            {
                self.pos += 1;
                if terminal {
                    self.discard_body_lines(1);
                } else {
                    match self.discard_tabbed_block_body(indent, column) {
                        TabbedBlockEnd::NextLine => {}
                        TabbedBlockEnd::EmptySlot => slots += 1,
                        TabbedBlockEnd::OutdentedItem => {
                            resumed_indent = self.lines.get(self.pos).map(|next| next.indent);
                        }
                    }
                }
                items.extend(std::iter::repeat_n(Value::Null, slots));
                continue;
            }
            if matches!(kind, SequenceKind::RenderingLayers) && compact_item {
                self.pos += 1;
                self.parse_compact_rendering_name(indent, column, &mut resumed_indent, &mut items);
                continue;
            }
            let item = if content.is_empty() {
                self.pos += 1;
                match self.peek_content() {
                    Some(next) if next.indent > line.indent => self.parse_block(next.indent)?,
                    _ => Value::Null,
                }
            } else if (compact_item && !matches!(kind, SequenceKind::RenderingLayers))
                || starts_block_map(content, matches!(kind, SequenceKind::SortingLayers))
            {
                // `- key: value` and `- - item`: the rest of the line opens a block at its column.
                self.lines[self.pos] = Line {
                    indent: column,
                    text: content,
                    ..line
                };
                self.parse_block(column)?
            } else {
                self.pos += 1;
                if self.tag_manager_lines.is_some() && content.starts_with(['\'', '"']) {
                    let (value, mut tail) =
                        self.parse_quoted_value(self.physical_suffix(content), line.number)?;
                    items.push(Value::Scalar(value));
                    while let Some(opening) = tail.as_deref().filter(|s| s.starts_with(['\'', '"']))
                    {
                        let (value, next) = self.parse_quoted_value(opening, line.number)?;
                        items.push(Value::Scalar(value));
                        tail = next;
                    }
                    if let Some(tail) = tail {
                        items.push(self.parse_plain_value(
                            tail.trim_end_matches([' ', '\t']).to_owned(),
                            line.indent,
                            Some(column),
                        ));
                    }
                    continue;
                }
                self.parse_inline(content, line.indent, line.number, Some((column, kind)))?
            };
            items.push(item);
        }
        items.shrink_to_fit();
        Ok(Value::Seq(items))
    }

    fn parse_compact_rendering_name(
        &mut self,
        sequence_indent: usize,
        column: usize,
        resumed_indent: &mut Option<usize>,
        items: &mut Vec<Value>,
    ) {
        let physical = self.tag_manager_lines.as_ref().unwrap();
        let first = &physical[self.pos - 1][column..];
        let mut value = if let Some(flow) = compact_rendering_flow(first) {
            let completed_slots = flow.entries - usize::from(flow.quote_tail.is_none());
            items.extend(std::iter::repeat_n(Value::Null, completed_slots));
            flow.quote_tail.map(str::to_owned)
        } else {
            let initial =
                compact_rendering_field(first, self.is_compact_rendering_child(self.pos, column));
            if initial == CompactField::EndsBody {
                self.discard_tag_manager_body();
                items.push(Value::Null);
                return;
            }
            (initial == CompactField::Literal).then(|| first.to_owned())
        };
        let mut after_blank = false;
        let mut extra_slot = false;
        while let Some(next) = self.lines.get(self.pos) {
            let text = &physical[self.pos][next.indent..];
            let token = text.trim_start_matches([' ', '\t']);
            if text.is_empty() {
                if next.indent >= column {
                    if self.pos + 1 < physical.len()
                        && let Some(value) = &mut value
                    {
                        value.push('\n');
                    }
                    after_blank = true;
                    self.pos += 1;
                    continue;
                }
                extra_slot = self.pos + 1 < physical.len();
                self.discard_tag_manager_body();
                break;
            }
            if next.indent >= column {
                // A mapping in the value column makes this a structured item, whose name
                // slot is empty. Consume its physical lines without parsing it as a name.
                match compact_rendering_field(
                    token,
                    self.is_compact_rendering_child(self.pos + 1, next.indent),
                ) {
                    CompactField::EndsBody => {
                        value = None;
                        self.discard_tag_manager_body();
                        break;
                    }
                    CompactField::Structured => value = None,
                    CompactField::Literal => {
                        if let Some(value) = &mut value {
                            if !after_blank {
                                value.push(' ');
                            }
                            value.push_str(text);
                        }
                    }
                }
                after_blank = false;
                self.pos += 1;
                continue;
            }
            if next.indent > sequence_indent && next.is_seq_item() {
                *resumed_indent = Some(next.indent);
            } else if !next.is_document_marker()
                && !(next.indent <= sequence_indent
                    && (next.is_seq_item()
                        || (!token.is_empty()
                            && !token.starts_with('#')
                            && !token.starts_with(['[', '{'])
                            && split_key(token, true).is_some())))
            {
                self.discard_tag_manager_body();
            }
            break;
        }
        let add_empty = extra_slot && value.is_some();
        items.push(value.map_or(Value::Null, Value::Scalar));
        if add_empty {
            items.push(Value::Null);
        }
    }

    fn is_compact_rendering_child(&self, pos: usize, min_indent: usize) -> bool {
        let physical = self.tag_manager_lines.as_ref().unwrap();
        self.lines.get(pos).is_some_and(|child| {
            let text = &physical[pos][child.indent..];
            let token = text.trim_start_matches([' ', '\t']);
            child.indent >= min_indent
                && !token.starts_with('#')
                && (text == "-"
                    || text.starts_with("- ")
                    || compact_rendering_field(token, true) == CompactField::Structured)
        })
    }

    fn discard_tabbed_block_body(
        &mut self,
        sequence_indent: usize,
        column: usize,
    ) -> TabbedBlockEnd {
        let physical = self.tag_manager_lines.as_ref().unwrap();
        let mut body_indent = None;
        while let Some(next) = self.lines.get(self.pos) {
            let raw = physical[self.pos];
            // The value starts at its own column, even after the sequence resumes deeper.
            if next.indent >= body_indent.unwrap_or(column) {
                if !next.is_blank() {
                    body_indent.get_or_insert(next.indent);
                }
                self.pos += 1;
                continue;
            }
            if next.indent > sequence_indent && next.is_seq_item() {
                return TabbedBlockEnd::OutdentedItem;
            }
            if next.indent <= sequence_indent
                && !next.is_blank()
                && !next.text.trim_start_matches([' ', '\t']).starts_with('#')
                && (next.is_document_marker()
                    || next.is_seq_item()
                    || starts_block_map(next.text, true))
            {
                return TabbedBlockEnd::NextLine;
            }
            let blank_slot = self.pos + 1 < physical.len() && raw.bytes().all(|b| b == b' ');
            self.discard_body_lines(1);
            return if blank_slot {
                TabbedBlockEnd::EmptySlot
            } else {
                TabbedBlockEnd::NextLine
            };
        }
        TabbedBlockEnd::NextLine
    }

    fn physical_suffix(&self, rest: &'a str) -> &'a str {
        self.tag_manager_lines.as_deref().map_or(rest, |lines| {
            let line = lines[self.pos - 1];
            // The block scanner trims lines. Quoted values can retain trailing spaces.
            debug_assert!(line.trim_end().ends_with(rest));
            let start = line.trim_end().len() - rest.len();
            &line[start..]
        })
    }

    fn parse_quoted_value(
        &mut self,
        opening: &str,
        number: usize,
    ) -> Result<(String, Option<String>)> {
        let quote = opening.as_bytes()[0];
        let physical = self.tag_manager_lines.as_deref();
        let mut text = opening.to_string();
        while !quoted_closed(&text, quote, physical.is_some()) {
            let Some(next) = self.lines.get(self.pos) else {
                bail!("line {}: unterminated quoted scalar", number + 1);
            };
            if physical.is_some() && next.indent == 0 && tag_manager_header(next.text).is_some() {
                // A Unity object header ends this document, even across a quoted line.
                text.push('\n');
                text.push(quote as char);
                break;
            }
            text.push('\n');
            text.push_str(physical.map_or(next.text, |lines| lines[self.pos]));
            self.pos += 1;
        }
        let (value, closing) = read_quoted(&text, 0, quote, physical.is_some())?;
        let tail = text[closing..].trim_start_matches([' ', '\t']);
        let tail = (physical.is_some() && !tail.is_empty()).then(|| tail.to_owned());
        Ok((value, tail))
    }

    /// A value that starts on the line of its key or `-`; continuation lines are deeper than
    /// `parent_indent`.
    fn parse_inline(
        &mut self,
        rest: &'a str,
        parent_indent: usize,
        number: usize,
        sequence: Option<(usize, SequenceKind)>,
    ) -> Result<Value> {
        match rest.as_bytes()[0] {
            b'{' | b'[' => {
                let physical = self.tag_manager_lines.as_deref();
                let typed_item = matches!(
                    sequence,
                    Some((
                        _,
                        SequenceKind::Names
                            | SequenceKind::RenderingLayers
                            | SequenceKind::SortingLayers
                    ))
                );
                let mut text = self.physical_suffix(rest).to_owned();
                loop {
                    let boundary = flow_boundary(&text, physical.is_some());
                    match boundary {
                        FlowBoundary::Complete => break,
                        FlowBoundary::StopsBlock if typed_item => {
                            self.discard_tag_manager_body();
                            return Ok(Value::Null);
                        }
                        FlowBoundary::StopsBlock if sequence.is_some() => {
                            self.discard_body_lines(1);
                            return Ok(Value::Null);
                        }
                        _ => {}
                    }
                    let Some(next) = self.lines.get(self.pos) else {
                        if typed_item {
                            return Ok(Value::Null);
                        }
                        bail!("line {}: unterminated flow collection", number + 1);
                    };
                    if typed_item
                        && !matches!(boundary, FlowBoundary::ContinuesQuote)
                        && (next.indent <= parent_indent
                            || physical.is_some_and(|lines| {
                                lines[self.pos].bytes().all(|b| matches!(b, b' ' | b'\t'))
                            }))
                    {
                        self.discard_tag_manager_body();
                        return Ok(Value::Null);
                    }
                    if physical.is_some()
                        && next.indent == 0
                        && tag_manager_header(next.text).is_some()
                    {
                        if typed_item {
                            return Ok(Value::Null);
                        }
                        bail!("line {}: unterminated flow collection", number + 1);
                    }
                    if let Some(lines) = physical {
                        text.push('\n');
                        text.push_str(lines[self.pos]);
                    } else if !next.comment {
                        text.push(' ');
                        text.push_str(next.text);
                    }
                    self.pos += 1;
                }
                let mut flow = Flow {
                    chars: text.as_bytes(),
                    pos: 0,
                    text: &text,
                    literal_strings: self.tag_manager_lines.is_some(),
                };
                let value = flow.value(false)?;
                Ok(value)
            }
            b'\'' | b'"' => {
                let (value, _) = self.parse_quoted_value(self.physical_suffix(rest), number)?;
                Ok(Value::Scalar(value))
            }
            _ if self.tag_manager_lines.is_some() && sequence.is_some() && rest.contains(":\t") => {
                Ok(Value::Null)
            }
            b'|' | b'>' => Ok(Value::Scalar(self.block_scalar(rest, parent_indent))),
            _ => Ok(self.parse_plain_value(
                rest.to_owned(),
                parent_indent,
                sequence.map(|(column, _)| column),
            )),
        }
    }

    fn parse_plain_value(
        &mut self,
        mut value: String,
        parent_indent: usize,
        sequence_indent: Option<usize>,
    ) -> Value {
        let mut pending_breaks = 0;
        let mut lookahead = self.pos;
        let continuation_indent = sequence_indent.unwrap_or(parent_indent + 1);
        while let Some(next) = self.lines.get(lookahead) {
            // In TagManager, an indented continuation can start with a literal hash.
            if next.comment
                && (self.tag_manager_lines.is_none()
                    || next.indent < continuation_indent
                    || pending_breaks != 0)
            {
                lookahead += 1;
                continue;
            }
            if next.is_blank() {
                pending_breaks += 1;
                lookahead += 1;
                continue;
            }
            if next.indent <= parent_indent {
                // Unity 6000.0.71f1's YAML reader continues a plain scalar value in an indented
                // block mapping onto following lines at the same indentation (indent > 0) as long
                // as the line is not a mapping key (no key/value `:` separator) or document marker.
                let same_indent_mapping_continuation = sequence_indent.is_none()
                    && self.tag_manager_lines.is_none()
                    && parent_indent > 0
                    && next.indent == parent_indent
                    && !next.is_document_marker()
                    && !next.is_document_end()
                    && split_key(next.text, false).is_none();
                if !same_indent_mapping_continuation {
                    break;
                }
            }
            if pending_breaks > 0 {
                value.extend(std::iter::repeat_n('\n', pending_breaks));
            } else {
                value.push(' ');
            }
            value.push_str(next.text);
            pending_breaks = 0;
            lookahead += 1;
            self.pos = lookahead;
        }
        scalar_or_null(value, self.tag_manager_lines.is_some())
    }

    fn block_scalar(&mut self, header: &str, parent_indent: usize) -> String {
        let literal = header.starts_with('|');
        let keep = header.contains('+');
        let strip = header.contains('-');
        let mut lines = Vec::new();
        let mut content_indent = None;
        while let Some(next) = self.lines.get(self.pos) {
            if next.comment {
                self.pos += 1;
                continue;
            }
            if !next.is_blank() && next.indent <= parent_indent {
                break;
            }
            if !next.is_blank() {
                content_indent.get_or_insert(next.indent);
            }
            lines.push(*next);
            self.pos += 1;
        }
        let base = content_indent.unwrap_or(parent_indent + 1);
        let mut out = String::new();
        for (i, line) in lines.iter().enumerate() {
            let text = if line.is_blank() {
                String::new()
            } else {
                format!(
                    "{}{}",
                    " ".repeat(line.indent.saturating_sub(base)),
                    line.text
                )
            };
            if i > 0 {
                let previous_blank = lines[i - 1].is_blank();
                out.push(if literal || previous_blank || line.is_blank() {
                    '\n'
                } else {
                    ' '
                });
            }
            out.push_str(&text);
        }
        if strip {
            out.truncate(out.trim_end_matches('\n').len());
        } else if !keep {
            out.truncate(out.trim_end_matches('\n').len());
            out.push('\n');
        }
        out
    }
}

fn scalar_or_null(text: String, literal_strings: bool) -> Value {
    match text.as_str() {
        "~" | "null" if !literal_strings => Value::Null,
        _ => Value::Scalar(text),
    }
}

fn is_tag_manager_list(key: &str) -> bool {
    matches!(
        key,
        "tags" | "layers" | "m_SortingLayers" | "m_RenderingLayers"
    )
}

/// A decoded key and the slice immediately after its separator. The value's leading whitespace
/// remains available to the TagManager reader.
fn split_key(text: &str, tab_separator: bool) -> Option<(String, &str)> {
    let bytes = text.as_bytes();
    if bytes[0] == b'\'' || bytes[0] == b'"' {
        let (key, end) = read_quoted(text, 0, bytes[0], false).ok()?;
        let rest = text[end..].trim_start();
        let rest = rest.strip_prefix(':')?;
        return Some((key, rest));
    }
    let separator = plain_key_end(text, tab_separator)?;
    Some((text[..separator].to_owned(), &text[separator + 1..]))
}

fn plain_key_end(text: &str, tab_separator: bool) -> Option<usize> {
    let bytes = text.as_bytes();
    bytes.iter().enumerate().position(|(at, &byte)| {
        byte == b':'
            && (matches!(bytes.get(at + 1), None | Some(b' '))
                || (tab_separator && bytes.get(at + 1) == Some(&b'\t')))
    })
}

fn compact_rendering_field(text: &str, has_child: bool) -> CompactField {
    let Some(mut separator) = plain_key_end(text, true) else {
        return CompactField::Literal;
    };
    if compact_rendering_flow(text).is_some_and(|flow| flow.quote_tail.is_some()) {
        return CompactField::EndsBody;
    }
    let bytes = text.as_bytes();
    if matches!(bytes[0], b'\'' | b'"') {
        // Once the line has a mapping delimiter, a quoted key must end against its colon.
        let Some(end) = quoted_token_end(bytes, 1, bytes[0], true) else {
            return CompactField::EndsBody;
        };
        if bytes.get(end) != Some(&b':') {
            return CompactField::EndsBody;
        }
        separator = end;
    }
    let mut value = text[separator + 1..].trim_start_matches([' ', '\t']);
    while !value.starts_with(['\'', '"', '[', '{']) {
        let Some(at) = plain_key_end(value, true) else {
            break;
        };
        value = value[at + 1..].trim_start_matches([' ', '\t']);
    }
    if value.is_empty() && !has_child {
        return CompactField::EndsBody;
    }
    CompactField::Structured
}

struct CompactRenderingFlow<'a> {
    entries: usize,
    quote_tail: Option<&'a str>,
}

// The first physical line can leave one empty slot for each mapping entry and a
// literal suffix after a final quote. A continuation only tests for that suffix.
fn compact_rendering_flow(text: &str) -> Option<CompactRenderingFlow<'_>> {
    let flow = text
        .strip_prefix("- ")
        .unwrap_or(text)
        .trim_start_matches([' ', '\t']);
    if !flow.starts_with(['[', '{']) {
        return None;
    }

    let bytes = flow.as_bytes();
    let mut depth = 0;
    let mut scalar_start = true;
    let mut mapping_value = false;
    let mut mapping_collection_depth = 0;
    let mut mapping_entry = false;
    let mut entries = 0;
    let mut quote_tail = None;
    let mut nested_quote = false;
    let mut at = 0;
    while let Some(&byte) = bytes.get(at) {
        at += 1;
        match byte {
            b'[' | b'{' => {
                depth += 1;
                if mapping_value && mapping_collection_depth == 0 {
                    mapping_collection_depth = depth;
                }
                scalar_start = true;
                mapping_value = false;
            }
            b']' | b'}' => {
                depth -= 1;
                if depth == 0 {
                    entries += usize::from(mapping_entry);
                    return (entries != 0).then_some(CompactRenderingFlow {
                        entries,
                        quote_tail,
                    });
                }
                if depth < mapping_collection_depth {
                    mapping_collection_depth = 0;
                }
                if depth == 1 && nested_quote && quote_tail.is_some() {
                    quote_tail = Some(flow[at..].trim_start_matches([' ', '\t']));
                    nested_quote = false;
                }
                scalar_start = false;
                mapping_value = false;
            }
            b',' => {
                if depth == 1 {
                    entries += usize::from(mapping_entry);
                    mapping_entry = false;
                }
                scalar_start = true;
                mapping_value = false;
            }
            b':' => {
                mapping_value = bytes
                    .get(at)
                    .is_some_and(|next| matches!(next, b' ' | b'\t'));
                if mapping_value {
                    mapping_entry = true;
                    quote_tail = None;
                }
                scalar_start = true;
            }
            b'\'' | b'"' if scalar_start => {
                at = quoted_token_end(bytes, at, byte, false)?;
                if mapping_value || mapping_collection_depth != 0 {
                    quote_tail = Some(flow[at..].trim_start_matches([' ', '\t']));
                    nested_quote = depth > 1;
                }
                scalar_start = false;
                mapping_value = false;
            }
            b' ' | b'\t' => {}
            _ => {
                scalar_start = false;
                mapping_value = false;
            }
        }
    }
    None
}

// Count structural delimiters in a tabbed block header and detect an absent final value.
fn tabbed_block_header(header: &str) -> Option<(usize, bool)> {
    if !header.contains(":\t") {
        return None;
    }
    let bytes = header.as_bytes();
    let mut at = 0;
    let mut slots = 0;
    let mut has_tab = false;
    while at < bytes.len() {
        let byte = bytes[at];
        at += 1;
        if byte != b':'
            || bytes
                .get(at)
                .is_some_and(|next| !matches!(next, b' ' | b'\t'))
        {
            continue;
        }
        slots += 1;
        has_tab |= bytes.get(at) == Some(&b'\t');
        while bytes
            .get(at)
            .is_some_and(|next| matches!(next, b' ' | b'\t'))
        {
            at += 1;
        }
        match bytes.get(at).copied() {
            None => return Some((slots, true)),
            Some(quote @ (b'\'' | b'"')) => match quoted_token_end(bytes, at + 1, quote, false) {
                Some(end) => at = end,
                None => return Some((slots, true)),
            },
            _ => {}
        }
    }
    Some((slots, !has_tab))
}

// Header recovery only needs the closing delimiter. It never decodes the token.
fn quoted_token_end(bytes: &[u8], mut at: usize, quote: u8, require_scalar: bool) -> Option<usize> {
    while let Some(byte) = bytes.get(at).copied() {
        if quote == b'"' && byte == b'\\' {
            let digits = match bytes.get(at + 1).copied()? {
                b'x' => 2,
                b'u' => 4,
                b'U' => 8,
                escape if b"0abtnvfre \t\"\\/N_LP".contains(&escape) => 0,
                _ => return None,
            };
            let start = at + 2;
            let end = start + digits;
            if !bytes.get(start..end)?.iter().all(u8::is_ascii_hexdigit) {
                return None;
            }
            if require_scalar && digits != 0 {
                let hex = std::str::from_utf8(&bytes[start..end]).ok()?;
                char::from_u32(u32::from_str_radix(hex, 16).ok()?)?;
            }
            at = end;
        } else if quote == b'\'' && byte == quote && bytes.get(at + 1) == Some(&quote) {
            at += 2;
        } else if byte == quote {
            return Some(at + 1);
        } else {
            at += 1;
        }
    }
    None
}

fn starts_block_map(content: &str, tab_separator: bool) -> bool {
    match content.as_bytes()[0] {
        b'{' | b'[' | b'|' | b'>' => false,
        b'\'' | b'"' => {
            let quote = content.as_bytes()[0];
            match read_quoted(content, 0, quote, false) {
                Ok((_, end)) => content[end..].trim_start().starts_with(':'),
                Err(_) => false,
            }
        }
        _ => split_key(content, tab_separator).is_some(),
    }
}

enum FlowBoundary {
    Complete,
    Continues,
    ContinuesQuote,
    StopsBlock,
}

fn flow_boundary(text: &str, tag_manager: bool) -> FlowBoundary {
    let mut depth = 0i32;
    let mut quote: Option<u8> = None;
    let mut scalar_start = true;
    let mut collections = Vec::new();
    let bytes = text.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        let c = bytes[i];
        match quote {
            Some(b'"') if c == b'\\' => i += 1,
            Some(q) if c == q => {
                if q == b'\'' && bytes.get(i + 1) == Some(&b'\'') {
                    i += 1;
                } else {
                    quote = None;
                }
            }
            Some(_) => {}
            None => {
                match c {
                    b'{' | b'[' => {
                        depth += 1;
                        if tag_manager {
                            collections.push((c == b'{').then_some(true));
                        }
                    }
                    b'}' | b']' => {
                        depth -= 1;
                        if tag_manager && depth == 0 {
                            return FlowBoundary::Complete;
                        }
                        collections.pop();
                    }
                    b'\'' | b'"' if !tag_manager || scalar_start => quote = Some(c),
                    _ => {}
                }
                if tag_manager {
                    match c {
                        b'{' | b'[' => scalar_start = true,
                        b',' => {
                            if let Some(Some(key)) = collections.last_mut() {
                                *key = true;
                            }
                            scalar_start = true;
                        }
                        b':' if matches!(collections.last(), Some(Some(true))) => {
                            *collections.last_mut().unwrap() = Some(false);
                            scalar_start = true;
                        }
                        b' ' | b'\t' | b'\n' => {}
                        _ => scalar_start = false,
                    }
                }
            }
        }
        i += 1;
    }
    if depth <= 0 && quote.is_none() {
        return FlowBoundary::Complete;
    }
    // Within a block item, a bare sequence opener or a break in a plain map value
    // ends this settings body. A quoted value and a completed entry can wrap.
    let last = text
        .trim_end_matches(|c: char| c.is_ascii_whitespace())
        .as_bytes()
        .last();
    let unfinished_map_value = matches!(collections.last(), Some(Some(false)))
        && !matches!(last, Some(b'\'' | b'"' | b']' | b'}'));
    if tag_manager {
        if quote.is_some() {
            return FlowBoundary::ContinuesQuote;
        }
        if last == Some(&b'[') || unfinished_map_value {
            return FlowBoundary::StopsBlock;
        }
    }
    FlowBoundary::Continues
}

fn quoted_closed(text: &str, quote: u8, tag_manager: bool) -> bool {
    read_quoted(text, 0, quote, tag_manager).is_ok()
}

/// Reads the quoted scalar starting at `start`; returns its value and the index after it.
/// Line breaks inside fold as YAML folds them: one break is a space, each blank line a newline.
fn read_quoted(text: &str, start: usize, quote: u8, tag_manager: bool) -> Result<(String, usize)> {
    let bytes = text.as_bytes();
    let indentation = |byte| byte == b' ' || (tag_manager && byte == b'\t');
    let mut out = String::new();
    let mut i = start + 1;
    let mut segment_start = i;
    while i < bytes.len() {
        let c = bytes[i];
        if c == quote {
            if quote == b'\'' && bytes.get(i + 1) == Some(&b'\'') {
                out.push_str(&text[segment_start..i]);
                out.push('\'');
                i += 2;
                segment_start = i;
                continue;
            }
            out.push_str(&text[segment_start..i]);
            return Ok((out, i + 1));
        }
        if c == b'\n' {
            let segment = &text[segment_start..i];
            out.push_str(if tag_manager {
                segment
            } else {
                segment.trim_end_matches(' ')
            });
            // Count the blank lines that follow.
            let mut breaks = 0;
            let mut j = i + 1;
            loop {
                while j < bytes.len() && indentation(bytes[j]) {
                    j += 1;
                }
                if j < bytes.len() && bytes[j] == b'\n' {
                    breaks += 1;
                    j += 1;
                } else {
                    break;
                }
            }
            if breaks == 0 {
                out.push(' ');
            } else {
                out.extend(std::iter::repeat_n('\n', breaks));
            }
            i = j;
            segment_start = i;
            continue;
        }
        if quote == b'"' && c == b'\\' {
            out.push_str(&text[segment_start..i]);
            let Some(&e) = bytes.get(i + 1) else {
                bail!("dangling escape");
            };
            i += 2;
            match e {
                b'n' => out.push('\n'),
                b't' | b'\t' => out.push('\t'),
                b'r' => out.push('\r'),
                b'0' => out.push('\0'),
                b'a' => out.push('\x07'),
                b'b' => out.push('\x08'),
                b'e' => out.push('\x1b'),
                b'f' => out.push('\x0c'),
                b'v' => out.push('\x0b'),
                b' ' => out.push(' '),
                b'/' => out.push('/'),
                b'"' => out.push('"'),
                b'\\' => out.push('\\'),
                b'N' => out.push('\u{85}'),
                b'_' => out.push('\u{a0}'),
                b'L' => out.push('\u{2028}'),
                b'P' => out.push('\u{2029}'),
                b'x' | b'u' | b'U' => {
                    let len = match e {
                        b'x' => 2,
                        b'u' => 4,
                        _ => 8,
                    };
                    let hex = text.get(i..i + len).unwrap_or_default();
                    let code = u32::from_str_radix(hex, 16)?;
                    out.push(char::from_u32(code).unwrap_or('\u{fffd}'));
                    i += len;
                }
                b'\n' => {
                    // An escaped line break joins the lines without a space.
                    while i < bytes.len() && indentation(bytes[i]) {
                        i += 1;
                    }
                }
                other => {
                    out.push('\\');
                    out.push(other as char);
                }
            }
            segment_start = i;
            continue;
        }
        i += 1;
    }
    bail!("unterminated quoted scalar")
}

struct Flow<'t> {
    chars: &'t [u8],
    pos: usize,
    text: &'t str,
    literal_strings: bool,
}

impl Flow<'_> {
    fn skip_ws(&mut self) {
        while self.pos < self.chars.len() && matches!(self.chars[self.pos], b' ' | b'\n' | b'\t') {
            self.pos += 1;
        }
    }

    fn value(&mut self, key: bool) -> Result<Value> {
        self.skip_ws();
        match self.chars.get(self.pos) {
            Some(b'{') => {
                self.pos += 1;
                let cap = count_flow_entries(self.chars, self.pos, b'}');
                let mut map = Map::from(Vec::with_capacity(cap));
                loop {
                    self.skip_ws();
                    match self.chars.get(self.pos) {
                        Some(b'}') => {
                            self.pos += 1;
                            break;
                        }
                        Some(b',') => {
                            self.pos += 1;
                            continue;
                        }
                        None => bail!("unterminated flow mapping"),
                        _ => {}
                    }
                    let at = self.pos;
                    let key = match self.value(true)? {
                        Value::Scalar(s) => s,
                        Value::Null => String::new(),
                        _ => bail!("flow mapping key is a collection"),
                    };
                    self.skip_ws();
                    let value = if self.chars.get(self.pos) == Some(&b':') {
                        self.pos += 1;
                        self.value(false)?
                    } else {
                        Value::Null
                    };
                    if self.pos == at {
                        bail!("expected a flow mapping entry");
                    }
                    map.0.push((key, value));
                }
                map.0.shrink_to_fit();
                Ok(Value::Map(map))
            }
            Some(b'[') => {
                self.pos += 1;
                let cap = count_flow_entries(self.chars, self.pos, b']');
                let mut items = Vec::with_capacity(cap);
                let mut implicit_items = false;
                loop {
                    self.skip_ws();
                    match self.chars.get(self.pos) {
                        Some(b']') => {
                            self.pos += 1;
                            break;
                        }
                        Some(b',') => {
                            self.pos += 1;
                            continue;
                        }
                        None => bail!("unterminated flow sequence"),
                        Some(b)
                            if self.literal_strings && !matches!(b, b'{' | b'[' | b'\'' | b'"') =>
                        {
                            let start = self.pos;
                            self.skip_plain(false);
                            if self.pos == start {
                                bail!("expected a flow sequence item");
                            }
                            let plain = &self.text[start..self.pos];
                            let terminal = self.chars.get(self.pos) == Some(&b']');
                            let count = items.len();
                            read_tag_manager_flow_names(
                                plain,
                                &mut items,
                                !(terminal && implicit_items),
                            );
                            implicit_items |= items.len() - count > 1;
                        }
                        _ => {
                            let at = self.pos;
                            let value = self.value(false)?;
                            if self.pos == at {
                                bail!("expected a flow sequence item");
                            }
                            items.push(value);
                        }
                    }
                }
                items.shrink_to_fit();
                Ok(Value::Seq(items))
            }
            Some(&q @ (b'\'' | b'"')) => {
                let (value, end) = read_quoted(self.text, self.pos, q, self.literal_strings)?;
                self.pos = end;
                Ok(Value::Scalar(value))
            }
            _ => {
                let start = self.pos;
                self.skip_plain(key);
                let text = self.text[start..self.pos].trim();
                Ok(if text.is_empty() {
                    Value::Null
                } else if self.literal_strings && text.contains('\n') {
                    let mut folded = String::with_capacity(text.len());
                    for line in text.split('\n') {
                        if !folded.is_empty() {
                            folded.push(' ');
                        }
                        folded.push_str(line.trim());
                    }
                    Value::Scalar(folded)
                } else {
                    scalar_or_null(text.to_string(), self.literal_strings)
                })
            }
        }
    }

    fn skip_plain(&mut self, key: bool) {
        while let Some(byte) = self.chars.get(self.pos) {
            match byte {
                b',' | b'}' | b']' => break,
                b':' if self.literal_strings && key => break,
                b':' if !self.literal_strings
                    && matches!(
                        self.chars.get(self.pos + 1),
                        None | Some(b' ' | b',' | b'}' | b']')
                    ) =>
                {
                    break;
                }
                _ => self.pos += 1,
            }
        }
    }
}

fn read_tag_manager_flow_names(plain: &str, items: &mut Vec<Value>, keep_invalid_slot: bool) {
    let mut name = String::new();
    for line in plain
        .trim_end_matches([' ', '\t', '\n'])
        .split('\n')
        .map(str::trim)
    {
        if line.is_empty() || line.starts_with('#') {
            if !name.is_empty() {
                items.push(Value::Scalar(std::mem::take(&mut name)));
            }
            if line.is_empty() {
                items.push(Value::Null);
                return;
            }
            items.push(Value::Scalar(line.to_owned()));
        } else if line.contains(":\t") || line.contains(": ") {
            // A map read as a string has an empty slot. An invalid tail after implicit
            // items ends the sequence without adding another slot.
            if keep_invalid_slot {
                items.push(Value::Null);
            }
            return;
        } else {
            if !name.is_empty() {
                name.push(' ');
            }
            name.push_str(line);
        }
    }
    if !name.is_empty() {
        items.push(Value::Scalar(name));
    }
}

/// Counts top-level entries inside a flow mapping or sequence starting right after `{` or `[`,
/// so small Unity flow collections (`{fileID: 0}`, `{x: 0, y: 0, z: 0}`) allocate exact capacity.
fn count_flow_entries(bytes: &[u8], mut pos: usize, close: u8) -> usize {
    let mut depth = 0usize;
    let mut entries = 0usize;
    let mut has_token = false;
    while pos < bytes.len() {
        match bytes[pos] {
            b' ' | b'\t' | b'\r' | b'\n' => {
                pos += 1;
            }
            b'"' => {
                has_token = true;
                pos += 1;
                while pos < bytes.len() {
                    if bytes[pos] == b'\\' {
                        pos = (pos + 2).min(bytes.len());
                    } else if bytes[pos] == b'"' {
                        pos += 1;
                        break;
                    } else {
                        pos += 1;
                    }
                }
            }
            b'\'' => {
                has_token = true;
                pos += 1;
                while pos < bytes.len() {
                    if bytes[pos] == b'\'' {
                        pos += 1;
                        if bytes.get(pos) == Some(&b'\'') {
                            pos += 1;
                        } else {
                            break;
                        }
                    } else {
                        pos += 1;
                    }
                }
            }
            b'{' | b'[' => {
                has_token = true;
                depth += 1;
                pos += 1;
            }
            b if b == close && depth == 0 => {
                if has_token {
                    entries += 1;
                }
                return entries;
            }
            b'}' | b']' => {
                depth = depth.saturating_sub(1);
                pos += 1;
            }
            b',' if depth == 0 => {
                if has_token {
                    entries += 1;
                    has_token = false;
                }
                pos += 1;
            }
            _ => {
                has_token = true;
                pos += 1;
            }
        }
    }
    if has_token { entries + 1 } else { entries }
}
