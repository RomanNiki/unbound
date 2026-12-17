//! OpenType layout records in font units, delegated to the shared `unbound_bundle::font_features`
//! implementation used by both desktop (`unbound-assets`) and mobile (`unbound-mobile-runtime`).
use crate::font::FontFace;

pub use unbound_bundle::font_features::{
    AdjustmentRecord, FontFeatures, LigatureRecord, MarkRecord, PairRecord,
};

impl FontFace {
    /// Ordered GPOS pair records in font units. Zero terminates a filtered glyph list.
    pub fn pair_adjustments(&self, glyphs: Option<&[u32]>, lookup: Option<i32>) -> Vec<PairRecord> {
        self.pair_adjustments_to(glyphs, lookup, None)
    }

    /// Pair records with an optional exact second glyph, without expanding other class members.
    pub fn pair_adjustments_to(
        &self,
        glyphs: Option<&[u32]>,
        lookup: Option<i32>,
        second: Option<u32>,
    ) -> Vec<PairRecord> {
        let face = self.face();
        let features = self.features.get_or_init(|| FontFeatures::read(&face));
        features.pair_adjustments_to(&face, glyphs, lookup, second)
    }

    /// All GSUB ligature records, or records starting with the requested glyphs. A zero glyph
    /// terminates a filtered input, as in TextCore's glyph list queries. No size scaling applies.
    pub fn ligatures(&self, glyphs: Option<&[u32]>, lookup: Option<i32>) -> Vec<LigatureRecord> {
        let features = self
            .features
            .get_or_init(|| FontFeatures::read(&self.face()));
        features.ligatures(glyphs, lookup)
    }

    /// Single-position adjustments in font units, including explicitly stored zero values.
    pub fn single_adjustments(&self, glyphs: &[u32], lookup: i32) -> Vec<AdjustmentRecord> {
        let features = self
            .features
            .get_or_init(|| FontFeatures::read(&self.face()));
        features.single_adjustments(glyphs, lookup)
    }

    /// GPOS mark attachments. Scalar queries can select glyph zero; list queries use it as a
    /// terminator. Missing matrix anchors follow the caller's compatibility profile.
    pub fn marks(
        &self,
        glyphs: Option<&[u32]>,
        lookup: Option<i32>,
        mark_to_mark: bool,
        zero_terminated: bool,
        preserve_missing: bool,
    ) -> Vec<MarkRecord> {
        let features = self
            .features
            .get_or_init(|| FontFeatures::read(&self.face()));
        features.marks(
            glyphs,
            lookup,
            mark_to_mark,
            zero_terminated,
            preserve_missing,
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pair_records_keep_both_values_subtable_order_duplicates_and_explicit_zero() {
        let face = FontFace::from_bytes(
            include_bytes!("../../../tests/projects/fontpairs/Assets/Fonts/PairOnly.ttf").to_vec(),
            0,
        )
        .unwrap();
        let id = |c| u32::from(face.glyph_index(c));
        let (a, v, t, small_a) = (id('A'), id('V'), id('T'), id('a'));
        let all = face.pair_adjustments(None, None);
        assert_eq!(all.len(), 12);
        assert_eq!(
            (all[0].first, all[0].second, all[0].first_values),
            (a, small_a, [0; 4])
        );
        assert_eq!(all[2].first_values, [10, 20, -30, 40]);
        assert_eq!(all[2].second_values, [-11, -21, 31, -41]);
        let list = face.pair_adjustments(Some(&[t, a, a]), Some(1));
        assert_eq!(
            list.iter().map(|r| (r.first, r.second)).collect::<Vec<_>>(),
            [(t, v), (a, small_a), (a, small_a), (a, v), (a, v)]
        );
        assert!(face.pair_adjustments(Some(&[a]), Some(0)).is_empty());
        assert_eq!(
            face.pair_adjustments(Some(&[a]), Some(3))[0].first_values[2],
            -72
        );
        assert!(face.pair_adjustments(Some(&[a + 65536]), None).is_empty());
        assert_eq!(
            face.pair_adjustments(Some(&[a, 0, t]), None),
            face.pair_adjustments(Some(&[a]), None)
        );
        assert!(face.legacy_kerning(13).is_empty());
    }

    #[test]
    fn pair_class_order_distinguishes_array_zero_and_explicit_zero_ranges() {
        for (bytes, count, zero_range) in [
            (
                include_bytes!("../../../tests/projects/fontpairs/Assets/Fonts/ClassZero.ttf")
                    .as_slice(),
                14,
                true,
            ),
            (
                include_bytes!("../../../tests/projects/fontpairs/Assets/Fonts/ClassRange.ttf")
                    .as_slice(),
                18,
                false,
            ),
        ] {
            let face = FontFace::from_bytes(bytes.to_vec(), 0).unwrap();
            let a = u32::from(face.glyph_index('A'));
            let zero = u32::from(face.glyph_index('o'));
            assert_eq!(face.pair_adjustments(None, None).len(), count);
            let all = face.pair_adjustments(None, Some(2));
            assert_eq!(all.iter().any(|r| r.second == zero), zero_range);
            if zero_range {
                assert_eq!(all[0].first, a);
                assert_eq!(all[0].second, zero);
                assert_eq!(all[1].second, zero);
                assert_eq!(all[0].first_values[2], -123);
            }
            let records = face.pair_adjustments(Some(&[a]), Some(2));
            assert_eq!(
                records
                    .iter()
                    .map(|r| r.first_values[2])
                    .collect::<Vec<_>>(),
                if zero_range {
                    vec![-123, -63, -63]
                } else {
                    vec![-63; 4]
                }
            );
        }
    }

    #[test]
    fn legacy_kern_is_independent_of_gpos_and_resets_its_pixel_size() {
        let face = FontFace::from_bytes(
            include_bytes!("../../../tests/projects/fontpairs/Assets/Fonts/Both.ttf").to_vec(),
            0,
        )
        .unwrap();
        let a = face.glyph_index('A');
        let v = face.glyph_index('V');
        let t = face.glyph_index('T');
        assert_eq!(face.legacy_kerning(13), [(a, v, -1.125), (t, v, 1.796875)]);
        assert_eq!(
            face.legacy_kerning_units(13),
            [(a, v, -177.0), (t, v, 283.0)]
        );
        assert_eq!(
            face.legacy_kerning(37),
            [(a, v, -3.203125), (t, v, 5.109375)]
        );
        assert_eq!(face.legacy_kerning(13), [(a, v, -1.125), (t, v, 1.796875)]);
        assert!(face.legacy_kerning(0).is_empty());
        assert_eq!(
            face.pair_adjustments(Some(&[u32::from(a)]), Some(3))[0].first_values[2],
            -72
        );
        let neither = FontFace::from_bytes(
            include_bytes!("../../../tests/projects/fontpairs/Assets/Fonts/Neither.ttf").to_vec(),
            0,
        )
        .unwrap();
        assert!(neither.legacy_kerning(13).is_empty());
        assert!(neither.pair_adjustments(None, None).is_empty());
    }

    #[test]
    fn class_pair_cache_and_scalar_queries_do_not_expand_the_cartesian_product() {
        let face = FontFace::from_bytes(
            include_bytes!("../../../tests/projects/fontpairs/Fixtures/LargeClasses.ttf").to_vec(),
            0,
        )
        .unwrap();
        let count = u32::from(face.face().number_of_glyphs());
        let first = count - 20000;
        let second = count - 10000;
        assert!(face.pair_adjustments(Some(&[first]), Some(1)).is_empty());
        assert!(
            face.pair_adjustments(Some(&[first - 1]), Some(0))
                .is_empty()
        );
        assert!(
            face.pair_adjustments_to(Some(&[first]), Some(0), Some(first))
                .is_empty()
        );
        let scalar = face.pair_adjustments_to(Some(&[first]), Some(0), Some(second));
        assert_eq!(scalar.len(), 1);
        assert_eq!(
            (scalar[0].first, scalar[0].second, scalar[0].first_values[2]),
            (first, second, -7)
        );
        let selected = face.pair_adjustments(Some(&[first]), Some(0));
        assert_eq!(selected.len(), 10000);
        assert_eq!(selected.first().unwrap().second, second);
        assert_eq!(selected.last().unwrap().second, count - 1);
        let (subtables, firsts_len, first_index_len, seconds_total) = face
            .features
            .get()
            .unwrap()
            .cached_pair_class_counts()
            .expect("expected compact class metadata");
        assert_eq!(subtables, 1);
        assert_eq!(firsts_len, 10000);
        assert_eq!(first_index_len, 10000);
        assert_eq!(seconds_total, 10000);
    }

    #[test]
    fn class_kern_controls_have_real_values_but_are_not_used_by_textcore() {
        for bytes in [
            include_bytes!("../../../tests/projects/fontpairs/Assets/Fonts/KernClass2.ttf")
                .as_slice(),
            include_bytes!("../../../tests/projects/fontpairs/Assets/Fonts/KernClass3.ttf")
                .as_slice(),
        ] {
            let face = FontFace::from_bytes(bytes.to_vec(), 0).unwrap();
            let (a, v) = (face.glyph_index('A'), face.glyph_index('V'));
            let parsed = face.face();
            let table = parsed.tables().kern.unwrap();
            assert_eq!(
                table
                    .subtables
                    .into_iter()
                    .next()
                    .unwrap()
                    .glyphs_kerning(ttf_parser::GlyphId(a), ttf_parser::GlyphId(v)),
                Some(-177)
            );
            assert!(face.legacy_kerning(13).is_empty());
            assert!(face.legacy_kerning_units(37).is_empty());
        }
    }

    fn font() -> FontFace {
        FontFace::from_bytes(
            include_bytes!("../../../tests/projects/fontfeatures/Assets/Fonts/Controlled.ttf")
                .to_vec(),
            0,
        )
        .unwrap()
    }

    fn mark_font() -> FontFace {
        FontFace::from_bytes(
            include_bytes!("../../../tests/projects/fontmarks/Assets/Fonts/Marks.ttf").to_vec(),
            0,
        )
        .unwrap()
    }

    #[test]
    fn single_adjustments_preserve_four_axes_extensions_and_zero_records() {
        let face = FontFace::from_bytes(
            include_bytes!("../../../tests/projects/fontsingles/Assets/Fonts/Singles.ttf").to_vec(),
            0,
        )
        .unwrap();
        let ids: Vec<u32> = ['A', 'f', 'i', 'l', 't']
            .into_iter()
            .map(|c| u32::from(face.glyph_index(c)))
            .collect();
        let records = face.single_adjustments(&ids, 0);
        assert_eq!(records.len(), 2);
        assert_eq!(records[0].values, [11, -12, 13, -14]);
        assert_eq!(records[1].values, [-21, 22, -23, 24]);
        let shared = face.single_adjustments(&ids, 1);
        assert_eq!(shared.len(), 2);
        assert_eq!(shared[0].values, [7, 8, 9, 10]);
        assert_eq!(shared[0].values, shared[1].values);
        let zero = face.single_adjustments(&ids, 2);
        assert_eq!(zero.len(), 1);
        assert_eq!(zero[0].glyph, ids[4]);
        assert_eq!(zero[0].values, [0; 4]);
        assert!(face.single_adjustments(&ids, 3).is_empty());
        assert_eq!(
            face.single_adjustments(&[ids[0], ids[0], ids[1], 0, ids[0]], 0)
                .len(),
            3
        );
        assert!(face.single_adjustments(&[ids[0] + 65536], 0).is_empty());
        assert!(face.single_adjustments(&ids, -1).is_empty());
    }

    #[test]
    fn mark_anchors_preserve_units_lookup_order_and_nullable_classes() {
        let face = mark_font();
        let records = face.marks(None, None, false, false, true);
        assert_eq!(records.len(), 8);
        assert_eq!(records[0].base_anchor, [300, 700]);
        assert_eq!(records[0].mark_anchor, [20, 120]);
        assert_eq!(records[5].base_anchor, [10, 16]);
        assert!(records[5].missing_anchor);
        assert_eq!(records[6].base_anchor, [333, 777]);
        assert_eq!(face.marks(None, None, false, false, false).len(), 7);
        assert_eq!(face.marks(None, Some(0), false, false, true).len(), 6);
        assert_eq!(face.marks(None, Some(1), false, false, true).len(), 2);
        assert!(face.marks(None, Some(2), false, false, true).is_empty());
        let stacked = face.marks(None, None, true, false, true);
        assert_eq!(stacked.len(), 4);
        assert_eq!(stacked[0].base_anchor, [30, 400]);
        assert_eq!(stacked[1].base_anchor, [-20, 350]);
    }

    #[test]
    fn mark_lists_repeat_bases_and_reject_wide_indices_without_aliasing() {
        let face = mark_font();
        let f = u32::from(face.glyph_index('f'));
        let records = face.marks(Some(&[f, f]), None, false, true, true);
        assert_eq!(records.len(), 6);
        assert_eq!(&records[..3], &records[3..]);
        assert_eq!(
            face.marks(Some(&[f, 0, f]), None, false, true, true).len(),
            3
        );
        assert!(
            face.marks(Some(&[f + 65536]), None, false, true, true)
                .is_empty()
        );
        assert!(face.marks(Some(&[]), None, true, true, true).is_empty());
    }

    #[test]
    fn ligatures_include_all_components_and_preserve_lookup_priority() {
        let face = font();
        let f = u32::from(face.glyph_index('f'));
        let i = u32::from(face.glyph_index('i'));
        let records = face.ligatures(Some(&[f]), None);
        assert_eq!(records[0].components, [f, f, i]);
        assert_eq!(records[1].components, [f, i]);
        assert_ne!(records[1].glyph, records.last().unwrap().glyph);
        assert_eq!(face.ligatures(Some(&[f]), Some(1)).len(), 3);
        assert_eq!(face.ligatures(Some(&[f]), Some(2)).len(), 1);
        assert!(face.ligatures(Some(&[f]), Some(0)).is_empty());
        assert!(face.ligatures(Some(&[f]), Some(-1)).is_empty());
    }

    #[test]
    fn filtered_lists_repeat_glyphs_and_stop_at_zero_without_truncation() {
        let face = font();
        let f = u32::from(face.glyph_index('f'));
        let once = face.ligatures(Some(&[f]), None);
        assert_eq!(face.ligatures(Some(&[f, f]), None).len(), 2 * once.len());
        assert_eq!(face.ligatures(Some(&[f, 0, f]), None), once);
        assert!(face.ligatures(Some(&[0, f]), None).is_empty());
        assert!(face.ligatures(Some(&[f + 65536]), None).is_empty());
        assert!(face.ligatures(Some(&[]), None).is_empty());
    }
}
