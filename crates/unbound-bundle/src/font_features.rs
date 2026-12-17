//! Pure-Rust OpenType layout and kerning table reader (`GPOS`, `GSUB`, `kern`) backed by
//! `ttf-parser`. Shared by desktop (`unbound-assets`) and mobile (`unbound-mobile-runtime`) so
//! kerning, pair/single adjustments, mark-to-base/mark-to-mark attachments, and ligatures stay
//! identical across platforms with zero duplicated shaping code.
//!
//! Queries preserve lookup, subtable and coverage order; filtered queries visit the caller's
//! glyphs in their given order.

use serde::Serialize;
use std::collections::{BTreeMap, HashSet};
use ttf_parser::{
    GlyphId, Tag,
    gpos::{PairAdjustment, PositioningSubtable, SingleAdjustment, ValueRecord},
    gsub::SubstitutionSubtable,
    opentype_layout::{ClassDefinition, Coverage},
};

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LigatureRecord {
    pub components: Vec<u32>,
    pub glyph: u32,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct MarkRecord {
    pub base: u32,
    pub base_anchor: [i16; 2],
    pub mark: u32,
    pub mark_anchor: [i16; 2],
    pub missing_anchor: bool,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct AdjustmentRecord {
    pub glyph: u32,
    pub values: [i16; 4],
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PairRecord {
    pub first: u32,
    pub second: u32,
    pub first_values: [i16; 4],
    pub second_values: [i16; 4],
}

fn values(value: ValueRecord<'_>) -> [i16; 4] {
    [
        value.x_placement,
        value.y_placement,
        value.x_advance,
        value.y_advance,
    ]
}

#[derive(Default)]
pub struct FontFeatures {
    ligatures: Vec<(u16, u16, LigatureRecord)>,
    singles: Vec<(u16, u16, AdjustmentRecord)>,
    pairs: std::sync::OnceLock<Vec<PairTable>>,
    mark_to_base: Vec<(u16, u16, MarkRecord)>,
    mark_to_mark: Vec<(u16, u16, MarkRecord)>,
}

impl FontFeatures {
    /// Returns `(subtable_count, firsts_len, first_index_len, total_seconds)` when the first cached
    /// pair-adjustment subtable is stored in compact class-matrix form.
    pub fn cached_pair_class_counts(&self) -> Option<(usize, usize, usize, usize)> {
        let cached = self.pairs.get()?;
        let first = cached.first()?;
        let PairData::Classes {
            firsts,
            first_index,
            seconds,
        } = &first.data
        else {
            return None;
        };
        Some((
            cached.len(),
            firsts.len(),
            first_index.len(),
            seconds.values().map(Vec::len).sum(),
        ))
    }
}

/// Visit the coverage in table order, retaining each explicit coverage index.
fn coverage(coverage: Coverage<'_>, mut visit: impl FnMut(u16, GlyphId)) {
    match coverage {
        Coverage::Format1 { glyphs } => {
            for (i, glyph) in glyphs.into_iter().enumerate() {
                visit(i as u16, glyph);
            }
        }
        Coverage::Format2 { records } => {
            for range in records {
                for glyph in range.start.0..=range.end.0 {
                    if let Some(i) = range.value.checked_add(glyph - range.start.0) {
                        visit(i, GlyphId(glyph));
                    }
                }
            }
        }
    }
}

fn second_classes(definition: ClassDefinition<'_>) -> BTreeMap<u16, Vec<GlyphId>> {
    let mut groups = BTreeMap::<u16, Vec<GlyphId>>::new();
    let mut add = |class, glyph| {
        groups.entry(class).or_default().push(GlyphId(glyph));
    };
    match definition {
        ClassDefinition::Format1 { start, classes } => {
            for (i, class) in classes.into_iter().enumerate() {
                // Array entries with value zero are omitted; an explicit zero-class range
                // is kept below (Unity 6000.0.71f1, tests/projects/fontpairs).
                if class != 0
                    && let Some(glyph) = start.0.checked_add(i as u16)
                {
                    add(class, glyph);
                }
            }
        }
        ClassDefinition::Format2 { records } => {
            for range in records {
                for glyph in range.start.0..=range.end.0 {
                    add(range.value, glyph);
                }
            }
        }
        ClassDefinition::Empty => {}
    }
    groups
}

struct PairTable {
    lookup: u16,
    subtable: u16,
    data: PairData,
}

enum PairData {
    Records(Vec<(u16, u16, PairRecord)>),
    Classes {
        firsts: Vec<(u32, u16)>,
        first_index: BTreeMap<u32, (u16, usize)>,
        seconds: BTreeMap<u16, Vec<GlyphId>>,
    },
}

fn read_pairs(data: &[u8], lookup: u16, subtable: u16, pair: PairAdjustment<'_>) -> PairTable {
    let data = match pair {
        PairAdjustment::Format1 {
            coverage: firsts,
            sets,
        } => {
            let mut records = Vec::new();
            if let Some(table) = positioning_subtable(data, lookup, subtable)
                && let (Some(a), Some(b)) = (word(table, 4), word(table, 6))
            {
                let stride = 2 + 2 * ((a & 255).count_ones() + (b & 255).count_ones()) as usize;
                coverage(firsts, |i, first| {
                    let Some(set) = sets.get(i) else { return };
                    let Some(keys) = offset16(table, 10 + usize::from(i) * 2) else {
                        return;
                    };
                    let Some(count) = word(keys, 0) else { return };
                    for j in 0..usize::from(count) {
                        let Some(second) = word(keys, 2 + j * stride) else {
                            break;
                        };
                        if let Some((a, b)) = set.get(GlyphId(second)) {
                            records.push((
                                lookup,
                                subtable,
                                PairRecord {
                                    first: u32::from(first.0),
                                    second: u32::from(second),
                                    first_values: values(a),
                                    second_values: values(b),
                                },
                            ));
                        }
                    }
                });
            }
            PairData::Records(records)
        }
        PairAdjustment::Format2 {
            coverage: covered,
            classes,
            ..
        } => {
            let mut firsts = Vec::new();
            let mut first_index = BTreeMap::new();
            coverage(covered, |_, first| {
                let class = classes.0.get(first);
                let glyph = u32::from(first.0);
                firsts.push((glyph, class));
                first_index.entry(glyph).or_insert((class, 0usize)).1 += 1;
            });
            PairData::Classes {
                firsts,
                first_index,
                seconds: second_classes(classes.1),
            }
        }
    };
    PairTable {
        lookup,
        subtable,
        data,
    }
}

impl PairTable {
    fn query(
        &self,
        face: &ttf_parser::Face<'_>,
        glyphs: Option<&[u32]>,
        second: Option<u32>,
        into: &mut Vec<PairRecord>,
    ) {
        let PairData::Classes {
            firsts,
            first_index,
            seconds,
        } = &self.data
        else {
            if let PairData::Records(records) = &self.data {
                into.extend(select(
                    records,
                    glyphs,
                    None,
                    true,
                    |r| r.first,
                    |r| second.is_none_or(|s| r.second == s),
                ));
            }
            return;
        };
        let Some(table) = face.tables().gpos else {
            return;
        };
        let Some(lookup) = table.lookups.get(self.lookup) else {
            return;
        };
        let Some(PositioningSubtable::Pair(PairAdjustment::Format2 {
            matrix, classes, ..
        })) = lookup.subtables.get(self.subtable)
        else {
            return;
        };
        let selected_second = if let Some(second) = second {
            let Ok(glyph) = u16::try_from(second) else {
                return;
            };
            let class = classes.1.get(GlyphId(glyph));
            let Some(members) = seconds.get(&class) else {
                return;
            };
            let lo = members.partition_point(|g| g.0 < glyph);
            let hi = members.partition_point(|g| g.0 <= glyph);
            Some((class, &members[lo..hi]))
        } else {
            None
        };
        let mut emit = |first, first_class, repeat, second_class, members: &[GlyphId]| {
            let Some((a, b)) = matrix.get((first_class, second_class)) else {
                return;
            };
            let (a, b) = (values(a), values(b));
            if a == [0; 4] && b == [0; 4] {
                return;
            }
            for _ in 0..repeat {
                for member in members {
                    into.push(PairRecord {
                        first,
                        second: u32::from(member.0),
                        first_values: a,
                        second_values: b,
                    });
                }
            }
        };
        if let Some(glyphs) = glyphs {
            for &glyph in glyphs.iter().take_while(|&&g| g != 0) {
                let Some(&(class, repeat)) = first_index.get(&glyph) else {
                    continue;
                };
                if let Some((second_class, members)) = selected_second {
                    emit(glyph, class, repeat, second_class, members);
                } else {
                    for (&second_class, members) in seconds {
                        emit(glyph, class, repeat, second_class, members);
                    }
                }
            }
        } else if let Some((second_class, members)) = selected_second {
            for &(first, class) in firsts {
                emit(first, class, 1, second_class, members);
            }
        } else {
            for (&second_class, members) in seconds {
                for &(first, class) in firsts {
                    emit(first, class, 1, second_class, members);
                }
            }
        }
    }
}

impl FontFeatures {
    pub fn read(face: &ttf_parser::Face<'_>) -> Self {
        let mut result = Self::default();
        if let Some(table) = face.tables().gsub {
            for lookup_index in 0..table.lookups.len() {
                let Some(lookup) = table.lookups.get(lookup_index) else {
                    continue;
                };
                for subtable_index in 0..lookup.subtables.len() {
                    let Some(SubstitutionSubtable::Ligature(subtable)) =
                        lookup.subtables.get(subtable_index)
                    else {
                        continue;
                    };
                    coverage(subtable.coverage, |i, first| {
                        let Some(set) = subtable.ligature_sets.get(i) else {
                            return;
                        };
                        for j in 0..set.len() {
                            let Some(ligature) = set.get(j) else { continue };
                            let mut components =
                                Vec::with_capacity(1 + ligature.components.len() as usize);
                            components.push(u32::from(first.0));
                            components
                                .extend(ligature.components.into_iter().map(|g| u32::from(g.0)));
                            result.ligatures.push((
                                lookup_index,
                                subtable_index,
                                LigatureRecord {
                                    components,
                                    glyph: u32::from(ligature.glyph.0),
                                },
                            ));
                        }
                    });
                }
            }
        }
        if let Some(table) = face.tables().gpos {
            let data = face
                .raw_face()
                .table(Tag::from_bytes(b"GPOS"))
                .unwrap_or(&[]);
            for lookup_index in 0..table.lookups.len() {
                let Some(lookup) = table.lookups.get(lookup_index) else {
                    continue;
                };
                for subtable_index in 0..lookup.subtables.len() {
                    let Some(subtable) = lookup.subtables.get(subtable_index) else {
                        continue;
                    };
                    if let PositioningSubtable::Single(single) = subtable {
                        coverage(single.coverage(), |i, glyph| {
                            let value = match single {
                                SingleAdjustment::Format1 { value, .. } => Some(value),
                                SingleAdjustment::Format2 { values, .. } => values.get(i),
                            };
                            if let Some(v) = value {
                                result.singles.push((
                                    lookup_index,
                                    subtable_index,
                                    AdjustmentRecord {
                                        glyph: u32::from(glyph.0),
                                        values: [
                                            v.x_placement,
                                            v.y_placement,
                                            v.x_advance,
                                            v.y_advance,
                                        ],
                                    },
                                ));
                            }
                        });
                        continue;
                    }
                    let header = mark_matrix(data, lookup_index, subtable_index);
                    let (marks, bases, anchors, matrix, output) = match subtable {
                        PositioningSubtable::MarkToBase(t) => (
                            t.mark_coverage,
                            t.base_coverage,
                            t.marks,
                            t.anchors,
                            &mut result.mark_to_base,
                        ),
                        PositioningSubtable::MarkToMark(t) => (
                            t.mark1_coverage,
                            t.mark2_coverage,
                            t.marks,
                            t.mark2_matrix,
                            &mut result.mark_to_mark,
                        ),
                        _ => continue,
                    };
                    coverage(marks, |mark_index, mark| {
                        let Some((class, mark_anchor)) = anchors.get(mark_index) else {
                            return;
                        };
                        if class >= matrix.cols {
                            return;
                        }
                        coverage(bases, |base_index, base| {
                            let (base_anchor, missing_anchor) = match matrix.get(base_index, class)
                            {
                                Some(a) => ([a.x, a.y], false),
                                None => match header
                                    .and_then(|h| null_anchor(h, base_index, class, matrix.cols))
                                {
                                    Some(a) => (a, true),
                                    None => return,
                                },
                            };
                            output.push((
                                lookup_index,
                                subtable_index,
                                MarkRecord {
                                    base: u32::from(base.0),
                                    base_anchor,
                                    mark: u32::from(mark.0),
                                    mark_anchor: [mark_anchor.x, mark_anchor.y],
                                    missing_anchor,
                                },
                            ));
                        });
                    });
                }
            }
        }
        result
    }

    /// Ordered GPOS pair records in font units. Zero terminates a filtered glyph list.
    pub fn pair_adjustments_to(
        &self,
        face: &ttf_parser::Face<'_>,
        glyphs: Option<&[u32]>,
        lookup: Option<i32>,
        second: Option<u32>,
    ) -> Vec<PairRecord> {
        let pairs = self.pairs.get_or_init(|| {
            let mut records = Vec::new();
            if let Some(table) = face.tables().gpos {
                let data = face
                    .raw_face()
                    .table(Tag::from_bytes(b"GPOS"))
                    .unwrap_or(&[]);
                for lookup_index in 0..table.lookups.len() {
                    let Some(lookup) = table.lookups.get(lookup_index) else {
                        continue;
                    };
                    for subtable_index in 0..lookup.subtables.len() {
                        if let Some(PositioningSubtable::Pair(pair)) =
                            lookup.subtables.get(subtable_index)
                        {
                            records.push(read_pairs(data, lookup_index, subtable_index, pair));
                        }
                    }
                }
            }
            records
        });
        let mut result = Vec::new();
        for table in pairs {
            if lookup.is_none_or(|index| index == i32::from(table.lookup)) {
                table.query(face, glyphs, second, &mut result);
            }
        }
        result
    }

    /// All GSUB ligature records, or records starting with the requested glyphs.
    pub fn ligatures(&self, glyphs: Option<&[u32]>, lookup: Option<i32>) -> Vec<LigatureRecord> {
        select(
            &self.ligatures,
            glyphs,
            lookup,
            true,
            |r| r.components[0],
            |_| true,
        )
    }

    /// Single-position adjustments in font units, including explicitly stored zero values.
    pub fn single_adjustments(&self, glyphs: &[u32], lookup: i32) -> Vec<AdjustmentRecord> {
        select(
            &self.singles,
            Some(glyphs),
            Some(lookup),
            true,
            |r| r.glyph,
            |_| true,
        )
    }

    /// GPOS mark attachments.
    pub fn marks(
        &self,
        glyphs: Option<&[u32]>,
        lookup: Option<i32>,
        mark_to_mark: bool,
        zero_terminated: bool,
        preserve_missing: bool,
    ) -> Vec<MarkRecord> {
        let records = if mark_to_mark {
            &self.mark_to_mark
        } else {
            &self.mark_to_base
        };
        select(
            records,
            glyphs,
            lookup,
            zero_terminated,
            |r| r.base,
            |r| preserve_missing || !r.missing_anchor,
        )
    }
}

/// Horizontal kerning in font units of pairs `(a, b)` from GPOS pair adjustments, else the `kern`
/// table. Only non-zero pairs are listed, each once.
pub fn kerning(
    face: &ttf_parser::Face<'_>,
    firsts: Option<&[u16]>,
    seconds: Option<&[u16]>,
) -> Vec<(u16, u16, i16)> {
    let every: Vec<u16> = (0..face.number_of_glyphs()).collect();
    let firsts = firsts.unwrap_or(&every);
    let seconds = seconds.unwrap_or(&every);
    let mut pairs: Vec<(u16, u16, i16)> = Vec::new();
    let mut seen = HashSet::new();
    if let Some(gpos) = face.tables().gpos {
        for lookup in gpos.lookups {
            for i in 0..lookup.subtables.len() {
                let Some(PositioningSubtable::Pair(pair)) =
                    lookup.subtables.get::<PositioningSubtable>(i)
                else {
                    continue;
                };
                for &a in firsts {
                    let first = GlyphId(a);
                    match &pair {
                        PairAdjustment::Format1 { coverage, sets } => {
                            let Some(set) = coverage.get(first).and_then(|index| sets.get(index))
                            else {
                                continue;
                            };
                            for &b in seconds {
                                if let Some((v, _)) = set.get(GlyphId(b))
                                    && v.x_advance != 0
                                    && seen.insert((a, b))
                                {
                                    pairs.push((a, b, v.x_advance));
                                }
                            }
                        }
                        PairAdjustment::Format2 {
                            coverage,
                            classes,
                            matrix,
                        } => {
                            if coverage.get(first).is_none() {
                                continue;
                            }
                            let class = classes.0.get(first);
                            for &b in seconds {
                                if let Some((v, _)) = matrix.get((class, classes.1.get(GlyphId(b))))
                                    && v.x_advance != 0
                                    && seen.insert((a, b))
                                {
                                    pairs.push((a, b, v.x_advance));
                                }
                            }
                        }
                    }
                }
            }
        }
    }
    if pairs.is_empty()
        && let Some(kern) = face.tables().kern
    {
        for sub in kern.subtables {
            if !sub.horizontal {
                continue;
            }
            for &a in firsts {
                for &b in seconds {
                    if let Some(v) = sub.glyphs_kerning(GlyphId(a), GlyphId(b))
                        && v != 0
                        && seen.insert((a, b))
                    {
                        pairs.push((a, b, v));
                    }
                }
            }
        }
    }
    pairs
}

/// Legacy `kern` table horizontal adjustments in pixels (or unscaled font units when `unscaled`).
pub fn legacy_kerning(
    face: &ttf_parser::Face<'_>,
    pixels: i32,
    unscaled: bool,
) -> Vec<(u16, u16, f32)> {
    let Some(table) = face.tables().kern else {
        return Vec::new();
    };
    let upem = f32::from(face.units_per_em().max(1));
    let scale = if unscaled {
        1.0
    } else {
        (pixels.max(1) as f32) / upem
    };
    let mut pairs: BTreeMap<(u16, u16), i32> = BTreeMap::new();
    for subtable in table.subtables {
        if !subtable.horizontal || subtable.has_cross_stream || subtable.variable {
            continue;
        }
        if let ttf_parser::kern::Format::Format0(f0) = subtable.format {
            for p in f0.pairs {
                let key = (p.left().0, p.right().0);
                if subtable.has_state_machine {
                    continue;
                }
                let entry = pairs.entry(key).or_insert(0);
                *entry += i32::from(p.value);
            }
        }
    }
    pairs
        .into_iter()
        .filter(|&(_, v)| v != 0)
        .map(|((a, b), v)| {
            let val = if unscaled {
                v as f32
            } else {
                ((v as f32) * scale).round()
            };
            (a, b, val)
        })
        .filter(|&(_, _, v)| v != 0.0)
        .collect()
}

fn select<T: Clone>(
    records: &[(u16, u16, T)],
    glyphs: Option<&[u32]>,
    lookup: Option<i32>,
    zero_terminated: bool,
    key: impl Fn(&T) -> u32,
    include: impl Fn(&T) -> bool,
) -> Vec<T> {
    let mut output = Vec::new();
    let mut start = 0;
    while start < records.len() {
        let group = (records[start].0, records[start].1);
        let end = start
            + records[start..]
                .iter()
                .take_while(|r| (r.0, r.1) == group)
                .count();
        if lookup.is_none_or(|l| l == i32::from(group.0)) {
            let group_records = &records[start..end];
            if let Some(glyphs) = glyphs {
                for glyph in glyphs.iter().take_while(|&&g| !zero_terminated || g != 0) {
                    output.extend(
                        group_records
                            .iter()
                            .filter(|r| key(&r.2) == *glyph && include(&r.2))
                            .map(|r| r.2.clone()),
                    );
                }
            } else {
                output.extend(
                    group_records
                        .iter()
                        .filter(|r| include(&r.2))
                        .map(|r| r.2.clone()),
                );
            }
        }
        start = end;
    }
    output
}

fn word(data: &[u8], at: usize) -> Option<u16> {
    Some(u16::from_be_bytes(
        data.get(at..at.checked_add(2)?)?.try_into().ok()?,
    ))
}

fn offset16(data: &[u8], at: usize) -> Option<&[u8]> {
    data.get(usize::from(word(data, at)?)..)
}

/// ttf-parser omits null matrix anchors. This bounded supplement retains the matrix header
/// coordinates needed by the measured TextCore queries (tests/projects/fontmarks).
fn mark_matrix(data: &[u8], lookup: u16, subtable: u16) -> Option<&[u8]> {
    const ANCHOR_MATRIX: usize = 10;
    offset16(positioning_subtable(data, lookup, subtable)?, ANCHOR_MATRIX)
}

fn positioning_subtable(data: &[u8], lookup: u16, subtable: u16) -> Option<&[u8]> {
    const LOOKUP_LIST: usize = 8;
    const SUBTABLE_OFFSETS: usize = 6;
    let list = offset16(data, LOOKUP_LIST)?;
    if lookup >= word(list, 0)? {
        return None;
    }
    let lookup = offset16(list, 2 + usize::from(lookup) * 2)?;
    if subtable >= word(lookup, 4)? {
        return None;
    }
    let mut table = offset16(lookup, SUBTABLE_OFFSETS + usize::from(subtable) * 2)?;
    if word(lookup, 0)? == 9 {
        let extension = u32::from_be_bytes(table.get(4..8)?.try_into().ok()?) as usize;
        table = table.get(extension..)?;
    }
    Some(table)
}

fn null_anchor(matrix: &[u8], row: u16, class: u16, classes: u16) -> Option<[i16; 2]> {
    if row >= word(matrix, 0)? || class >= classes {
        return None;
    }
    let index = usize::from(row) * usize::from(classes) + usize::from(class);
    if word(matrix, 2 + index * 2)? != 0 {
        return None;
    }
    Some([word(matrix, 2)? as i16, word(matrix, 4)? as i16])
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scalar_selection_can_query_zero_and_malformed_headers_are_ignored() {
        let records = [(0, 0, 0u32), (0, 0, 1u32)];
        assert_eq!(
            select(&records, Some(&[0]), None, false, |&r| r, |_| true),
            [0]
        );
        assert!(select(&records, Some(&[0, 1]), None, true, |&r| r, |_| true).is_empty());
        assert_eq!(null_anchor(&[], 0, 0, 1), None);
        assert_eq!(null_anchor(&[0, 1, 0, 0], 0, 0, 1), None);
        assert_eq!(null_anchor(&[0, 1, 0, 4, 0, 0], 0, 0, 1), None);
        assert_eq!(mark_matrix(&[0; 12], 0, 0), None);
    }
}
