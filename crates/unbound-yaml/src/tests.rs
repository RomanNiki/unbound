use super::*;

const SCENE: &str = r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_ObjectHideFlags: 0
  serializedVersion: 6
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Layer: 0
  m_Name: Player Root
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_LocalRotation: {x: 0, y: 0.7071068, z: 0, w: 0.7071068}
  m_LocalPosition: {x: 1.5, y: -2, z: 3e-05}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!114 &102
MonoBehaviour:
  m_GameObject: {fileID: 100}
  m_Script: {fileID: 11500000, guid: 0123456789abcdef0123456789abcdef,
    type: 3}
  speed: 4.5
  title: 'It''s a long title that
    wraps onto the next line'
  quoted: "tab\there А"
  plain: a plain scalar that
    continues
  items:
  - name: first
    value: 1
  - name: second
    value: 2
  nested:
    list:
    - 1
    - 2
    empty: {}
  matrix:
  - - 1
    - 2
  emptyValue:
  last: end
--- !u!1001 &200 stripped
PrefabInstance:
  m_ObjectHideFlags: 0
"#;

#[test]
fn reads_a_scene() {
    let docs = parse_documents(SCENE).unwrap();
    assert_eq!(docs.len(), 4);
    let go = &docs[0];
    assert_eq!(
        (go.class_id, go.file_id, go.type_name.as_str()),
        (1, 100, "GameObject")
    );
    assert_eq!(go.body.get("m_Name").unwrap().as_str(), Some("Player Root"));
    let components = go.body.get("m_Component").unwrap().as_seq().unwrap();
    assert_eq!(components.len(), 2);
    assert_eq!(
        components[1]
            .get("component")
            .unwrap()
            .as_ref()
            .unwrap()
            .file_id,
        102
    );

    let t = &docs[1].body;
    assert_eq!(t.path("m_LocalPosition.y").unwrap().as_f64(), Some(-2.0));
    assert_eq!(t.path("m_LocalPosition.z").unwrap().as_f64(), Some(3e-5));
    assert_eq!(t.get("m_Children").unwrap().as_seq().unwrap().len(), 0);

    let mb = &docs[2].body;
    let script = mb.get("m_Script").unwrap().as_ref().unwrap();
    assert_eq!(script.file_id, 11500000);
    assert_eq!(script.guid.to_string(), "0123456789abcdef0123456789abcdef");
    assert_eq!(script.kind, 3);
    assert_eq!(
        mb.get("title").unwrap().as_str(),
        Some("It's a long title that wraps onto the next line")
    );
    assert_eq!(
        mb.get("quoted").unwrap().as_str(),
        Some("tab\there \u{410}")
    );
    assert_eq!(
        mb.get("plain").unwrap().as_str(),
        Some("a plain scalar that continues")
    );
    let items = mb.get("items").unwrap().as_seq().unwrap();
    assert_eq!(items[1].get("name").unwrap().as_str(), Some("second"));
    assert_eq!(items[1].get("value").unwrap().as_i64(), Some(2));
    assert_eq!(mb.path("nested.list").unwrap().as_seq().unwrap().len(), 2);
    assert_eq!(mb.path("nested.empty").unwrap().as_map().unwrap().len(), 0);
    let matrix = mb.get("matrix").unwrap().as_seq().unwrap();
    assert_eq!(matrix[0].as_seq().unwrap().len(), 2);
    assert_eq!(mb.get("emptyValue"), Some(&Value::Null));
    assert_eq!(mb.get("last").unwrap().as_str(), Some("end"));

    assert!(docs[3].stripped);
    assert_eq!(docs[3].class_id, 1001);
}

#[test]
fn reads_a_meta_file() {
    let meta = "fileFormatVersion: 2\nguid: 5f1f4ea6a1d7a7a4bb3f0f1d3b4a1c2e\nTextureImporter:\n  internalIDToNameTable: []\n  spriteSheet:\n    sprites: []\n  spritePixelsToUnits: 100\n  userData: \n  assetBundleName: \n";
    let value = parse_value(meta).unwrap();
    assert_eq!(
        value.get("guid").unwrap().as_guid().unwrap().to_string(),
        "5f1f4ea6a1d7a7a4bb3f0f1d3b4a1c2e"
    );
    assert_eq!(
        value
            .path("TextureImporter.spritePixelsToUnits")
            .unwrap()
            .as_i64(),
        Some(100)
    );
    assert_eq!(value.path("TextureImporter.userData"), Some(&Value::Null));
}

#[test]
fn ordinary_documents_skip_comments_in_flow_and_below_block_indentation() {
    let text = "flow: [can't,\n  # owner's note\n  won't]\ntext: |\n    content\n  # layout note\nother: true\n";
    let value = parse_value(text).unwrap();
    let flow = value.get("flow").unwrap().as_seq().unwrap();
    assert_eq!(flow[0].as_str(), Some("can't"));
    assert_eq!(flow[1].as_str(), Some("won't"));
    assert_eq!(value.get("text").unwrap().as_str(), Some("content\n"));
    assert_eq!(value.get("other").unwrap().as_bool(), Some(true));
}

#[test]
fn tag_manager_reads_literal_names_and_indented_hash_continuations() {
    let first = "a".repeat(76);
    let second = "b".repeat(77);
    let edge = "c".repeat(75);
    let text = format!(
        "--- !u!78 &1\nTagManager:\n  tags:\n  - null\n  - ~\n  - \n  - Ordinary\n   # layout\n  - Short\n    # explanatory note\n  - '{first}\n\n    #quoted'\n  - {first}\n    {second}\n    #tail\n  - {edge}\n    # width\n  - Shorter\n     # deeper\n  layers: [null, ~]\n  m_SortingLayers:\n  - name: Sort\n     #layer\n    uniqueID: 42\n"
    );
    let documents = super::parse_documents_with(&text, true).unwrap();
    let body = &documents[0].body;
    let tags = body.get("tags").unwrap().as_seq().unwrap();
    assert_eq!(tags[0].as_str(), Some("null"));
    assert_eq!(tags[1].as_str(), Some("~"));
    assert_eq!(tags[2], Value::Null);
    assert_eq!(tags[3].as_str(), Some("Ordinary"));
    assert_eq!(tags[4].as_str(), Some("Short # explanatory note"));
    assert_eq!(tags[5], Value::Scalar(format!("{first}\n#quoted")));
    assert_eq!(tags[6], Value::Scalar(format!("{first} {second} #tail")));
    assert_eq!(tags[7], Value::Scalar(format!("{edge} # width")));
    assert_eq!(tags[8].as_str(), Some("Shorter # deeper"));
    assert_eq!(body.get("layers").unwrap().as_seq().unwrap(), &tags[..2]);
    let sorting = body.get("m_SortingLayers").unwrap().as_seq().unwrap();
    assert_eq!(
        sorting[1].get("name").unwrap().as_str(),
        Some("Sort #layer")
    );
    assert_eq!(sorting[1].get("uniqueID").unwrap().as_i64(), Some(42));
}

#[test]
fn tag_manager_strings_leave_generic_nulls_and_comments_intact() {
    let line = "a".repeat(76);
    let text = format!(
        "--- !u!78 &1\nTagManager:\n  tags:\n  - null\n  - ~\n  -\n  - {line}\n    #tail\n"
    );
    let ordinary = parse_documents(&text).unwrap();
    let tags = ordinary[0].body.get("tags").unwrap().as_seq().unwrap();
    assert_eq!(&tags[..3], &[const { Value::Null }; 3]);
    assert_eq!(tags[3].as_str(), Some(line.as_str()));
}

#[test]
fn tag_manager_distinguishes_quoted_markers_from_document_boundaries() {
    let text = "--- !u!78 &1\nTagManager:\n  tags:\n  - 'Literal\n--- !u!78 &bad'\n  - Following\n--- # tail\n--- &2\nTagManager:\n  tags:\n  - Second\n";
    let documents = super::parse_documents_with(text, true).unwrap();
    assert_eq!(documents.len(), 1);
    let tags = documents[0].body.get("tags").unwrap().as_seq().unwrap();
    assert_eq!(tags[0].as_str(), Some("Literal --- !u!78 &bad"));
    assert_eq!(tags[1].as_str(), Some("Following"));
}

#[test]
fn tag_manager_selects_objects_and_stops_at_document_end() {
    let text = concat!(
        "---\n--- &8\nIgnored:\n  list: [\n",
        "--- !u!78 &1\nTagManager:\n  tags:\n  - Ordinary\n...\n",
        "--- &2\nIgnored:\n  list: [\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    assert_eq!(documents.len(), 1);
    let tags = documents[0].body.get("tags").unwrap().as_seq().unwrap();
    assert_eq!(tags[0].as_str(), Some("Ordinary"));
}

#[test]
fn tag_manager_tagged_headers_can_end_a_quoted_line() {
    for header in ["---  !u!78 &2'", "---\t!u!78\t&2'", "---!u!78&2x'"] {
        let text =
            format!("--- !u!78 &1\nTagManager:\n  tags:\n  - 'Lead\n{header}\n  - Following\n");
        let documents = super::parse_documents_with(&text, true).unwrap();
        assert_eq!(documents.len(), 2);
        let tags = documents[0].body.get("tags").unwrap().as_seq().unwrap();
        assert_eq!(tags.len(), 1);
        assert_eq!(tags[0].as_str(), Some("Lead "));
        assert_eq!(documents[1].file_id, 2);
    }
}

#[test]
fn tag_manager_quoted_whitespace_preserves_value_characters() {
    let text = concat!(
        "--- !u!78 &1\nTagManager:\n  tags:\n",
        "  - \"Left\t\n    Right\"\n",
        "  - \"Left\\\n    \tRight\"\n",
        "  - 'Left\n    \u{a0}Right'\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    let tags = documents[0].body.get("tags").unwrap().as_seq().unwrap();
    assert_eq!(tags[0].as_str(), Some("Left\t Right"));
    assert_eq!(tags[1].as_str(), Some("LeftRight"));
    assert_eq!(tags[2].as_str(), Some("Left \u{a0}Right"));
}

#[test]
fn tag_manager_quoted_items_preserve_padding_and_read_the_remaining_text() {
    let text = concat!(
        "--- !u!78 &1\nTagManager:\n  tags:\n",
        "  - \"Left\\  \n    Right\" # Comment\n",
        "  - 'Plain  \n    Single'\n",
        "  - \"Tail  \\\t  \n    End\"   \n",
        "  - \"Double\" 'Second'\n",
        "  - \"NoGap\"#Joined\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    let tags = documents[0].body.get("tags").unwrap().as_seq().unwrap();
    assert_eq!(
        tags.iter()
            .map(|value| value.as_str().unwrap())
            .collect::<Vec<_>>(),
        [
            "Left   Right",
            "# Comment",
            "Plain   Single",
            "Tail  \t   End",
            "Double",
            "Second",
            "NoGap",
            "#Joined"
        ]
    );
}

#[test]
fn tag_manager_continues_the_plain_item_after_a_quote() {
    let text =
        "--- !u!78 &1\nTagManager:  \n  tags:\n  - \"Ordinary\" Second\n    Tail\n  - Following\n";
    let documents = super::parse_documents_with(text, true).unwrap();
    let tags = documents[0].body.get("tags").unwrap().as_seq().unwrap();
    assert_eq!(
        tags.iter()
            .map(|tag| tag.as_str().unwrap())
            .collect::<Vec<_>>(),
        ["Ordinary", "Second Tail", "Following"]
    );
}

#[test]
fn tag_manager_flow_names_keep_apostrophes_and_quoted_padding() {
    let text = "--- !u!78 &1\nTagManager:\n  m_RenderingLayers: [Default, Designer's Layer, \"Before  \n    After\"] # note\n";
    let documents = super::parse_documents_with(text, true).unwrap();
    let names = documents[0]
        .body
        .get("m_RenderingLayers")
        .unwrap()
        .as_seq()
        .unwrap();
    assert_eq!(
        names
            .iter()
            .map(|name| name.as_str().unwrap())
            .collect::<Vec<_>>(),
        ["Default", "Designer's Layer", "Before   After"]
    );
}

#[test]
fn tag_manager_flow_distinguishes_plain_folding_from_standalone_names() {
    let text = "--- !u!78 &1\nTagManager:\n  m_RenderingLayers: [Default,\n    # note\n    Plain\n    Wrapped, \"Left\n    #literal\"]\n  m_SortingLayers: [{name:\n    Main, uniqueID: 42}]\n";
    let documents = super::parse_documents_with(text, true).unwrap();
    let body = &documents[0].body;
    let names = body.get("m_RenderingLayers").unwrap().as_seq().unwrap();
    assert_eq!(
        names
            .iter()
            .map(|name| name.as_str().unwrap())
            .collect::<Vec<_>>(),
        ["Default", "# note", "Plain Wrapped", "Left #literal"]
    );
    assert_eq!(
        body.get("m_SortingLayers").unwrap().as_seq().unwrap()[1]
            .get("name")
            .unwrap()
            .as_str(),
        Some("Main")
    );
}

#[test]
fn tag_manager_flow_recovers_empty_items_and_reads_tight_mapping_values() {
    let text = "--- !u!78 &1\nTagManager:\n  tags:\t[Ignored]\n  m_RenderingLayers: [Default, A:\tB, Plain\n\n    Wrapped]\n  m_SortingLayers: [{name:\"Tight\", uniqueID: 42}]\n";
    let documents = super::parse_documents_with(text, true).unwrap();
    let body = &documents[0].body;
    assert!(body.get("tags").unwrap().as_seq().unwrap().is_empty());
    assert_eq!(
        body.get("m_RenderingLayers")
            .unwrap()
            .as_seq()
            .unwrap()
            .iter()
            .map(|name| name.as_str().unwrap_or(""))
            .collect::<Vec<_>>(),
        ["Default", "", "Plain", ""]
    );
    assert_eq!(
        body.get("m_SortingLayers").unwrap().as_seq().unwrap()[1]
            .get("name")
            .unwrap()
            .as_str(),
        Some("Tight")
    );
}

#[test]
fn tag_manager_recovers_discarded_lists_at_the_measured_boundary() {
    for (tag_field, retains_rendering) in [
        ("tags:\t\n  - Ordinary", true),
        ("tags:  \n  # note before tags\n  - Ordinary", false),
        ("tags:\t\n  # note before tags\n  - Ordinary", false),
    ] {
        let text = format!(
            "--- !u!78 &1\nTagManager:\n  {tag_field}\n\n  m_RenderingLayers: [Default, ~]\n\n\
             --- !u!78 &2\nTagManager:\n  tags: [Following]\n"
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let body = &documents[0].body;
        assert!(body.get("tags").unwrap().as_seq().unwrap().is_empty());
        assert_eq!(body.get("m_RenderingLayers").is_some(), retains_rendering);
        assert_eq!(
            documents[1].body.get("tags").unwrap().as_seq().unwrap()[0].as_str(),
            Some("Following")
        );
    }
}

#[test]
fn tag_manager_block_tabs_distinguish_names_and_sorting_entries() {
    let text = "--- !u!78 &1\nTagManager:\n  tags:\n  - A:\tB\n  - Ordinary\n  m_SortingLayers:\n  - name:\tNext\n    uniqueID: 42\n    locked: 0\n  m_RenderingLayers: [Default, CustomDraw]\n";
    let documents = super::parse_documents_with(text, true).unwrap();
    let body = &documents[0].body;
    let names = body.get("tags").and_then(Value::as_seq).unwrap();
    assert_eq!(names[0], Value::Null);
    assert_eq!(names[1].as_str(), Some("Ordinary"));
    let sorting = &body.get("m_SortingLayers").and_then(Value::as_seq).unwrap()[1];
    assert_eq!(sorting.get("name").and_then(Value::as_str), Some("Next"));
    assert_eq!(sorting.get("uniqueID").and_then(Value::as_i64), Some(42));
    let rendering = body
        .get("m_RenderingLayers")
        .and_then(Value::as_seq)
        .unwrap();
    assert_eq!(rendering[1].as_str(), Some("CustomDraw"));
}

#[test]
fn tag_manager_tabs_are_classified_at_the_value_boundary() {
    let text = concat!(
        "--- !u!78 &1\nTagManager:\n",
        "  \"tags\":\t[Ordinary]\n",
        "  m_SortingLayers:\n",
        "  - {name: \"Fore:\tGround\", uniqueID: 42, locked: 0}\n",
        "  -  {name: Next, uniqueID: 77, locked: 0}\n",
        "  m_RenderingLayers: [Default, After]\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    let body = &documents[0].body;
    assert!(body.get("tags").and_then(Value::as_seq).unwrap().is_empty());
    let sorting = body.get("m_SortingLayers").and_then(Value::as_seq).unwrap();
    assert_eq!(
        sorting[1].get("name").and_then(Value::as_str),
        Some("Fore:\tGround")
    );
    assert_eq!(sorting[1].get("uniqueID").and_then(Value::as_i64), Some(42));
    assert_eq!(sorting[2].get("name").and_then(Value::as_str), Some("Next"));
    let rendering = body
        .get("m_RenderingLayers")
        .and_then(Value::as_seq)
        .unwrap();
    assert_eq!(rendering[1].as_str(), Some("After"));
}

#[test]
fn tag_manager_tabbed_block_scalar_retains_an_empty_rendering_slot() {
    let text = concat!(
        "--- !u!78 &1\nTagManager:\n",
        "  m_RenderingLayers:\n",
        "  - Default\n",
        "  - | # Marker:\tcomment\n",
        "  - After\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    let rendering = documents[0]
        .body
        .get("m_RenderingLayers")
        .and_then(Value::as_seq)
        .unwrap();
    assert_eq!(rendering[1], Value::Null);
    assert_eq!(rendering[2].as_str(), Some("After"));
}

#[test]
fn tag_manager_tabbed_block_scalar_discards_its_body() {
    let text = concat!(
        "--- !u!78 &1\nTagManager:\n",
        "  m_RenderingLayers:\n",
        "  - Default\n",
        "  - | # Marker:\tcomment\n",
        "    Body\n",
        "  - > # Folded:\tcomment\n",
        "    Folded body\n",
        "  - Tail\n",
        "  tags: [Ordinary]\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    let body = &documents[0].body;
    let rendering = body
        .get("m_RenderingLayers")
        .and_then(Value::as_seq)
        .unwrap();
    assert_eq!(rendering[1..3], [Value::Null, Value::Null]);
    assert_eq!(rendering[3].as_str(), Some("Tail"));
    let tags = body.get("tags").and_then(Value::as_seq).unwrap();
    assert_eq!(tags[0].as_str(), Some("Ordinary"));
}

#[test]
fn tag_manager_tabbed_block_preserves_slots_and_stops_at_shallow_boundaries() {
    for (boundary, extra_slot, keeps_tail) in [
        ("", false, true),
        ("    \t\n", false, true),
        ("    # body\n", false, true),
        ("\n\n", true, false),
        ("  \n", true, false),
        ("\t\n", false, false),
        ("  # boundary\n", false, false),
        ("   # boundary\n", false, false),
        ("  \t# boundary\n", false, false),
        ("  Boundary words\n", false, false),
    ] {
        let text = format!(
            concat!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
                "  - | # Mark: er:\tcomment: More\n    Body\n",
                "{boundary}",
                "  - Tail\n  tags: [Ordinary]\n",
            ),
            boundary = boundary,
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let body = &documents[0].body;
        let rendering = body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        let empty_slots = 3 + usize::from(extra_slot);
        assert_eq!(rendering.len(), 1 + empty_slots + usize::from(keeps_tail));
        assert!(
            rendering[1..=empty_slots]
                .iter()
                .all(|value| *value == Value::Null)
        );
        if keeps_tail {
            assert_eq!(rendering.last().and_then(Value::as_str), Some("Tail"));
        }
        assert_eq!(body.get("tags").is_some(), keeps_tail);
    }
}

#[test]
fn tag_manager_tabbed_block_counts_quoted_and_terminal_delimiters() {
    for (header, slots, keeps_tail) in [
        ("| # Mark: \"Quoted: Text\":\tcomment", 2, true),
        ("| # Mark: \"Quot\\éed\":\tcomment", 1, false),
        ("| # Mark: \"Quot\\xZZed\":\tcomment", 1, false),
        ("| # Mark: \"Quoted:\tText\"", 1, false),
        ("| # Marker:\t", 1, false),
        ("| # Marker:\tcomment:", 2, false),
        ("| # Marker:\tcomment: ", 2, false),
    ] {
        let text = format!(
            "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n  - {header}\n    Body\n  - Tail\n",
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let rendering = documents[0]
            .body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert!(
            rendering[1..=slots]
                .iter()
                .all(|value| *value == Value::Null)
        );
        assert_eq!(rendering.len(), 1 + slots + usize::from(keeps_tail));
    }
}

#[test]
fn tag_manager_tabbed_block_can_resume_at_consecutive_outdented_items() {
    for quote in ["", "'"] {
        let text = format!(
            concat!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
                "  - | # Marker:\tcomment\n    Body\n",
                "   - {quote}First extra{quote}\n   - {quote}Second extra{quote}\n",
                "  - Tail\n",
            ),
            quote = quote,
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let rendering = documents[0]
            .body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(rendering[1], Value::Null);
        assert_eq!(rendering[2].as_str(), Some("First extra"));
        assert_eq!(rendering[3].as_str(), Some("Second extra"));
        assert_eq!(rendering[4].as_str(), Some("Tail"));
    }
}

#[test]
fn tag_manager_resumed_block_body_starts_at_the_value_column() {
    for (body_indent, keeps_tail) in [("     ", false), ("      ", true)] {
        let text = format!(
            concat!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
                "  - | # Mark:\tcomment\n      Body\n",
                "    - | # Two:\tcomment\n{body_indent}Body\n",
                "   - More\n  - Tail\n  tags: [Following]\n",
            ),
            body_indent = body_indent,
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let body = &documents[0].body;
        let rendering = body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(rendering[1..3], [Value::Null, Value::Null]);
        assert_eq!(rendering.len(), if keeps_tail { 5 } else { 3 });
        if keeps_tail {
            assert_eq!(rendering[3].as_str(), Some("More"));
            assert_eq!(rendering[4].as_str(), Some("Tail"));
        }
        assert_eq!(body.get("tags").is_some(), keeps_tail);
    }
}

#[test]
fn tag_manager_wrapped_block_collection_requires_deeper_lines() {
    for (continuation, keeps_tail) in [
        ("  ]\n", false),
        ("   ]\n", false),
        ("    ]\n", true),
        ("\n    ]\n", false),
        ("    \n    ]\n", false),
    ] {
        let text = format!(
            concat!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
                "  - | # Marker:\tcomment\n    Body\n",
                "   - [First,\n{continuation}  - Tail\n  tags: [Following]\n",
            ),
            continuation = continuation,
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let body = &documents[0].body;
        let rendering = body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(rendering[1], Value::Null);
        if keeps_tail {
            assert_eq!(rendering[2].as_seq().unwrap()[0].as_str(), Some("First"));
            assert_eq!(rendering[3].as_str(), Some("Tail"));
        } else {
            assert_eq!(rendering[2..], [Value::Null]);
        }
        assert_eq!(body.get("tags").is_some(), keeps_tail);
    }
}

#[test]
fn tag_manager_block_collection_allows_a_quoted_value_across_the_dash_column() {
    let text = concat!(
        "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
        "  - | # Marker:\tcomment\n    Body\n",
        "   - [\"First\n  Second\"]\n",
        "  - Tail\n  tags: [Following]\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    let body = &documents[0].body;
    let rendering = body
        .get("m_RenderingLayers")
        .and_then(Value::as_seq)
        .unwrap();
    assert_eq!(rendering[1], Value::Null);
    assert_eq!(
        rendering[2].as_seq().unwrap()[0].as_str(),
        Some("First Second")
    );
    assert_eq!(rendering[3].as_str(), Some("Tail"));
    assert!(body.get("tags").is_some());
}

#[test]
fn tag_manager_incomplete_block_collection_at_eof_leaves_an_empty_slot() {
    for item in ["[First,", "[\"First"] {
        for end in ["", "\n"] {
            let text = format!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n  - {item}{end}",
            );
            let documents = super::parse_documents_with(&text, true).unwrap();
            let rendering = documents[0]
                .body
                .get("m_RenderingLayers")
                .and_then(Value::as_seq)
                .unwrap();
            assert_eq!(rendering[1..], [Value::Null]);
        }
    }
}

#[test]
fn tag_manager_typed_flow_recovery_preserves_the_next_document() {
    for remaining in [
        "[First,\n]\n  - Tail\n  tags: [Discarded]\n",
        "[\"First\n",
        "{name: \"First\n",
    ] {
        let text = format!(
            concat!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
                "  - | # Marker:\tcomment\n    Body\n",
                "   - {remaining}",
                "--- !u!78 &2\nTagManager:\n  tags: [Following]\n",
            ),
            remaining = remaining,
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        assert_eq!(documents.len(), 2);
        let body = &documents[0].body;
        let rendering = body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(rendering[0].as_str(), Some("Default"));
        assert_eq!(rendering[1..], [Value::Null, Value::Null]);
        assert!(body.get("tags").is_none());
        let tags = documents[1]
            .body
            .get("tags")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(tags[0].as_str(), Some("Following"));
    }
}

#[test]
fn tag_manager_generic_sequences_keep_their_flow_continuations() {
    let text = concat!(
        "--- !u!78 &1\nTagManager:\n  unknown:\n  - [First,\n  ]\n  - - [Nested,\n    ]\n",
        "  m_RenderingLayers:\n  - Default\n  - - [Second,\n    ]\n  - Tail\n",
        "  tags: [Following]\n",
    );
    let documents = super::parse_documents_with(text, true).unwrap();
    let body = &documents[0].body;
    let unknown = body.get("unknown").and_then(Value::as_seq).unwrap();
    assert_eq!(unknown[0].as_seq().unwrap()[0].as_str(), Some("First"));
    let nested = unknown[1].as_seq().unwrap()[0].as_seq().unwrap();
    assert_eq!(nested[0].as_str(), Some("Nested"));
    let rendering = body
        .get("m_RenderingLayers")
        .and_then(Value::as_seq)
        .unwrap();
    assert_eq!(rendering[2].as_str(), Some("Tail"));
    assert_eq!(rendering[1].as_str(), Some("- [Second, ]"));
    let tags = body.get("tags").and_then(Value::as_seq).unwrap();
    assert_eq!(tags[0].as_str(), Some("Following"));
}

#[test]
fn tag_manager_compact_rendering_names_follow_the_value_column() {
    let cases: &[(&str, &[Option<&str>], bool)] = &[
        (
            "[First,\n    ]\n",
            &[Some("- [First, ]"), Some("Tail")],
            true,
        ),
        ("[First,\n   ]\n", &[Some("- [First,")], false),
        ("[First,\n]\n", &[Some("- [First,")], false),
        ("First\n   Continued\n", &[Some("- First")], false),
        (
            "First\n   - Next\n",
            &[Some("- First"), Some("Next"), Some("Tail")],
            true,
        ),
        ("First\n    name: Next\n", &[None, Some("Tail")], true),
        ("First\n    - Nested: Value\n", &[None, Some("Tail")], true),
        (
            "First\n    | # Label: text\n      Body\n",
            &[None, Some("Tail")],
            true,
        ),
        (
            "First\n    |\n      Body\n",
            &[Some("- First | Body"), Some("Tail")],
            true,
        ),
        (
            "First  \n    Second  \n",
            &[Some("- First   Second  "), Some("Tail")],
            true,
        ),
        ("First\n  # comment\n  - After\n", &[Some("- First")], false),
        ("First\n   \n    Second\n", &[Some("- First"), None], false),
        (
            "First\n    \n    Second\n",
            &[Some("- First\nSecond"), Some("Tail")],
            true,
        ),
        ("First\n    \n", &[Some("- First\n"), Some("Tail")], true),
        (
            "First  \n    \n    \n    Second\n",
            &[Some("- First  \n\nSecond"), Some("Tail")],
            true,
        ),
        (
            "First\n    \t\n    Second\n",
            &[Some("- First \t Second"), Some("Tail")],
            true,
        ),
        ("First\n  \t\n    Second\n", &[Some("- First")], false),
        ("First\n    - Nested: Value\n\n", &[None], false),
        ("{Name: Value}\n    Second\n", &[None, Some("Tail")], true),
        ("First:\t\n    Body\n", &[None], false),
        ("First:\tValue\n    Body\n", &[None, Some("Tail")], true),
        ("First:\n    Key: Value\n", &[None, Some("Tail")], true),
        (
            "First:\t\n      Child: Value\n",
            &[None, Some("Tail")],
            true,
        ),
        ("First:\n      - Value\n", &[None, Some("Tail")], true),
        (
            "First\n    Key:\n      Child: Value\n",
            &[None, Some("Tail")],
            true,
        ),
        ("First\n    Key:\n\n      Child: Value\n", &[None], false),
        ("First\n    Key: Value:\n      Child\n", &[None], false),
        (
            "First\n    Key: Value:\n      Child: Next\n",
            &[None, Some("Tail")],
            true,
        ),
        ("First\n      Key:\n    Child: Value\n", &[None], false),
        ("First\n    Key:\n      Child:\u{a0}\n", &[None], false),
        (
            "First\n      Key:\n      Child: Value\n",
            &[None, Some("Tail")],
            true,
        ),
        ("First\n    Key: \"Value\":\n", &[None, Some("Tail")], true),
        ("First\n    {Key: Value}\n", &[None, Some("Tail")], true),
        ("First\n    {Key: \"Value: Next\"}\n", &[None], false),
        ("First\n    {Key: \"Value\",}\n", &[None], false),
        (
            "First\n    {Key: \"Value: Next\", Other: Plain}\n",
            &[None, Some("Tail")],
            true,
        ),
        (
            "{Key: \"Value: Next\"}\n",
            &[None, Some("}"), Some("Tail")],
            true,
        ),
        ("{Key:\"Value: Next\"}\n", &[None, Some("Tail")], true),
        ("First\n    {}\n", &[Some("- First {}"), Some("Tail")], true),
        ("First\n    \"\\uD800\": Value\n", &[None], false),
        (
            "First\n    \"\\U00010000\": Value\n",
            &[None, Some("Tail")],
            true,
        ),
        ("First\n    \"Key\"\u{a0}: Value\n", &[None], false),
        ("First\n    \"Key\" : Value\n", &[None], false),
        ("First\n    \"Key\\xZZ\": Value\n", &[None], false),
        ("First\n    \"Key: Value\"\n", &[None], false),
        (
            "First\n    \"Key: Value\":Other\n",
            &[None, Some("Tail")],
            true,
        ),
        ("First\n    \"Key\": Value\n", &[None, Some("Tail")], true),
        (
            "First\n    \"Key\":\u{a0}Value\n",
            &[Some("- First \"Key\":\u{a0}Value"), Some("Tail")],
            true,
        ),
        (
            "First\n    {Key: {Inner: \"Value\"}, Other: Plain}\n",
            &[None, Some("Tail")],
            true,
        ),
        (
            "First\n    [\"Key: Value\", \"Other\"]\n",
            &[None, Some("Tail")],
            true,
        ),
        (
            "{Key: \"Value\", Other: Plain}\n",
            &[None, None, Some("Tail")],
            true,
        ),
        (
            "{Key: {Inner: Plain, Other: \"Value\"}}\n",
            &[None, Some("}"), Some("Tail")],
            true,
        ),
        ("First\n    {Key: [\"Value: Next\"]}\n", &[None], false),
        (
            "First\n    {Key: [\"Value\"], Other: Plain}\n",
            &[None, Some("Tail")],
            true,
        ),
        (
            "First\n    [{Key: Plain}, \"Other\"]\n",
            &[None, Some("Tail")],
            true,
        ),
        ("First\n    {Key: {\"Inner\":Plain}}\n", &[None], false),
    ];
    for &(tail, names, keeps_fields) in cases {
        let text = format!(
            concat!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
                "  - - {tail}  - Tail\n  tags: [Following]\n",
            ),
            tail = tail,
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let body = &documents[0].body;
        let rendering = body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        let actual: Vec<_> = rendering[1..].iter().map(Value::as_str).collect();
        assert_eq!(actual, names, "{tail:?}");
        assert_eq!(body.get("tags").is_some(), keeps_fields);
    }
}

#[test]
fn tag_manager_retains_the_field_before_an_orphaned_dash() {
    for padding in ["", "\t", "\t\t", "\t "] {
        let text = format!(
            "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n  - - First\n  {padding}tags: [Tabbed]\n  - Tail\n  tags: [Following]\n--- !u!78 &2\nTagManager:\n  tags: [Second]\n"
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        assert_eq!(documents.len(), 2);
        let tags = |doc: &super::Document, name| {
            assert_eq!(
                doc.body.get("tags").and_then(Value::as_seq).unwrap()[0].as_str(),
                Some(name)
            );
        };
        tags(&documents[0], "Tabbed");
        tags(&documents[1], "Second");
    }
}

#[test]
fn tag_manager_bare_dash_ends_a_names_list_without_adding_a_slot() {
    for (padding, keeps_tail) in [("", false), (" ", true)] {
        let text = format!(
            concat!(
                "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n",
                "  - | # Marker:\tcomment\n    Body\n",
                "   -{padding}\n   - Next\n  - Tail\n  tags: [Following]\n",
            ),
            padding = padding,
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let body = &documents[0].body;
        let rendering = body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(rendering[1], Value::Null);
        if keeps_tail {
            assert_eq!(rendering[2], Value::Null);
            assert_eq!(rendering[3].as_str(), Some("Next"));
            assert_eq!(rendering[4].as_str(), Some("Tail"));
        } else {
            assert_eq!(rendering.len(), 2);
        }
        assert_eq!(body.get("tags").is_some(), keeps_tail);
    }
}

#[test]
fn tag_manager_tabbed_block_blank_slot_requires_a_line_break() {
    for (end, slot_count) in [("\n  ", 2), ("\n  \n", 3), ("\n\n", 3), ("\n", 2), ("", 2)] {
        let text = format!(
            "--- !u!78 &1\nTagManager:\n  m_RenderingLayers:\n  - Default\n  - | # Marker:\tcomment\n    Body{end}",
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let rendering = documents[0]
            .body
            .get("m_RenderingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(rendering.len(), slot_count);
    }
}

#[test]
fn tag_manager_sorting_collections_read_values_in_source_order() {
    for (items, expected) in [
        (
            "{name: Custom, uniqueID: 42, locked: 0}",
            vec![("Default", 0), ("", 1), ("", 1)],
        ),
        (
            "{first: {name: Other, uniqueID: 77}, unused: [One, Two], last: {name: Tail}}",
            vec![("Default", 0), ("Other", 77), ("", 1), ("Tail", 1)],
        ),
    ] {
        let text = format!("--- !u!78 &1\nTagManager:\n  m_SortingLayers: {items}\n");
        let documents = super::parse_documents_with(&text, true).unwrap();
        let layers = documents[0]
            .body
            .get("m_SortingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        let layers: Vec<_> = layers
            .iter()
            .map(|layer| {
                (
                    layer.get("name").and_then(Value::as_str).unwrap(),
                    layer.get("uniqueID").and_then(Value::as_i64).unwrap(),
                )
            })
            .collect();
        assert_eq!(layers, expected);
    }
}

#[test]
fn tag_manager_sorting_ids_read_the_decimal_prefix() {
    for (text, id) in [
        ("4.2e1", 4),
        ("+17", 17),
        ("-19.75", 4_294_967_277),
        ("0x2A", 0),
        ("' 0043 follow'", 43),
        ("absent", 0),
    ] {
        let document = format!(
            "--- !u!78 &1\nTagManager:\n  m_SortingLayers:\n  - name: Default\n    uniqueID: 0\n  - name: Custom\n    uniqueID: {text}\n"
        );
        let documents = super::parse_documents_with(&document, true).unwrap();
        let layers = documents[0]
            .body
            .get("m_SortingLayers")
            .and_then(Value::as_seq)
            .unwrap();
        assert_eq!(layers[1].get("uniqueID").and_then(Value::as_i64), Some(id));
    }
}

#[test]
fn tag_manager_block_collections_stop_at_the_measured_breaks() {
    for (item, has_following) in [
        ("[First,\n    More]", true),
        ("[First\n    Tail]", true),
        ("[\"First:\n    Tail\"]", true),
        ("{\n    key: Value}", true),
        ("[\n    Dropped]", false),
        ("{key: Wrong\n    Tail}", false),
    ] {
        let text = format!(
            "--- !u!78 &1\nTagManager:\n  tags:\n  - Ordinary\n  - {item}\n  - Following\n  m_RenderingLayers: [Default, ~]\n"
        );
        let documents = super::parse_documents_with(&text, true).unwrap();
        let body = &documents[0].body;
        let tags = body.get("tags").and_then(Value::as_seq).unwrap();
        assert_eq!(tags[0].as_str(), Some("Ordinary"));
        assert!(tags[1].as_str().is_none());
        assert_eq!(
            tags.get(2).and_then(Value::as_str),
            has_following.then_some("Following")
        );
        assert_eq!(body.get("m_RenderingLayers").is_some(), has_following);
    }
}

#[test]
fn tag_manager_flow_mapping_items_do_not_erase_following_names() {
    for (flow, expected) in [
        (
            "[Default, {name: [Wrong]}, After]",
            vec!["Default", "", "After"],
        ),
        ("[Default, A:  B, After]", vec!["Default", "", "After"]),
        (
            "[Default,\n    # note\n    Custom, A:\tB]",
            vec!["Default", "# note", "Custom"],
        ),
        (
            "[Default,\n    # note\n    Custom, A:\tB, After]",
            vec!["Default", "# note", "Custom", "", "After"],
        ),
    ] {
        let text = format!("--- !u!78 &1\nTagManager:\n  m_RenderingLayers: {flow}\n");
        let documents = super::parse_documents_with(&text, true).unwrap();
        let names = documents[0]
            .body
            .get("m_RenderingLayers")
            .unwrap()
            .as_seq()
            .unwrap();
        assert_eq!(
            names
                .iter()
                .map(|name| name.as_str().unwrap_or(""))
                .collect::<Vec<_>>(),
            expected
        );
    }
}

#[test]
fn reads_multiline_double_quoted_and_blank_lines() {
    let text = "a: \"first\n  second\n\n  third\"\nb: 'x\n\n  y'\nc: |\n  line1\n  line2\nd: 1\n";
    let value = parse_value(text).unwrap();
    assert_eq!(
        value.get("a").unwrap().as_str(),
        Some("first second\nthird")
    );
    assert_eq!(value.get("b").unwrap().as_str(), Some("x\ny"));
    assert_eq!(value.get("c").unwrap().as_str(), Some("line1\nline2\n"));
    assert_eq!(value.get("d").unwrap().as_i64(), Some(1));
}

#[test]
fn document_end_marker_ends_meta_and_preserves_multi_document_streams() {
    let meta = "fileFormatVersion: 2\nguid: d2fe5546f775c47d2820aa5e8a715f53\nMonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  userData: ''\n  assetBundleName: ''\n  assetBundleVariant: ''\n...\n";
    let value = parse_value(meta).unwrap();
    assert_eq!(
        value.get("guid").unwrap().as_guid().unwrap().to_string(),
        "d2fe5546f775c47d2820aa5e8a715f53"
    );
    assert_eq!(
        value.path("MonoImporter.executionOrder").unwrap().as_i64(),
        Some(0)
    );

    // Trailing whitespace and comments on the document-end line, plus trailing content after it.
    let with_comment = "a: 1\nb: 2\n...   # end of document\nignored: 3\n";
    let v = parse_value(with_comment).unwrap();
    assert_eq!(v.get("a").unwrap().as_i64(), Some(1));
    assert_eq!(v.get("b").unwrap().as_i64(), Some(2));
    assert!(v.get("ignored").is_none());

    let with_tab_comment = "a: 1\n...\t# tab comment\n";
    assert_eq!(
        parse_value(with_tab_comment)
            .unwrap()
            .get("a")
            .unwrap()
            .as_i64(),
        Some(1)
    );

    // A document containing only `...` parses as Null.
    assert_eq!(parse_value("...\n").unwrap(), Value::Null);

    // Multi-document `---` stream with `...` markers between and after documents.
    let stream = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &10\nGameObject:\n  m_Name: First\n... # doc 1 end\n# inter-document note\n--- !u!4 &20\nTransform:\n  m_LocalPosition: {x: 1, y: 2, z: 3}\n...\n";
    let docs = parse_documents(stream).unwrap();
    assert_eq!(docs.len(), 2);
    assert_eq!(docs[0].body.get("m_Name").unwrap().as_str(), Some("First"));
    assert_eq!(
        docs[1].body.path("m_LocalPosition.y").unwrap().as_f64(),
        Some(2.0)
    );
}

#[test]
fn document_end_marker_edge_cases_in_scalars_and_invalid_lines() {
    // `...` inside quoted scalars, inline plain values, and indented block scalars is content.
    let text = "plain: ...\ndouble: \"...\"\nsingle: '...'\nquoted_multi: \"line1\n  ...\n  line2\"\nblock: |\n  before\n  ...\n  after\nafter: ok\n...\n";
    let v = parse_value(text).unwrap();
    assert_eq!(v.get("plain").unwrap().as_str(), Some("..."));
    assert_eq!(v.get("double").unwrap().as_str(), Some("..."));
    assert_eq!(v.get("single").unwrap().as_str(), Some("..."));
    assert_eq!(
        v.get("quoted_multi").unwrap().as_str(),
        Some("line1 ... line2")
    );
    assert_eq!(
        v.get("block").unwrap().as_str(),
        Some("before\n...\nafter\n")
    );
    assert_eq!(v.get("after").unwrap().as_str(), Some("ok"));

    // Non-marker lines starting with `...` at column 0 are still rejected as invalid map entries.
    assert!(parse_value("a: 1\n...foo\n").is_err());
    assert!(parse_value("a: 1\n...#notcomment\n").is_err());
    assert!(parse_value("a: 1\n... trailing\n").is_err());
}

#[test]
fn value_size_and_parsed_collection_capacities_are_compact() {
    assert!(
        std::mem::size_of::<Value>() <= 40,
        "Value grew to {} bytes",
        std::mem::size_of::<Value>()
    );
    let ref_val = parse_value("ref: {fileID: 12345}\nvec: {x: 1, y: 2, z: 3}\nempty: {}\nnested: {a: [1, 2], b: \"x,y,z\", c: 'p,''q'}\nlist:\n  - one\n  - two\n").unwrap();
    let Value::Map(root) = &ref_val else {
        panic!("expected root map");
    };
    assert_eq!(root.0.capacity(), root.0.len());
    let Value::Map(r) = root.get("ref").unwrap() else {
        panic!("expected ref map");
    };
    assert_eq!(r.0.len(), 1);
    assert_eq!(r.0.capacity(), 1);
    let Value::Map(v) = root.get("vec").unwrap() else {
        panic!("expected vec map");
    };
    assert_eq!(v.0.len(), 3);
    assert_eq!(v.0.capacity(), 3);
    let Value::Map(empty) = root.get("empty").unwrap() else {
        panic!("expected empty map");
    };
    assert_eq!(empty.0.capacity(), 0);
    let Value::Map(nested) = root.get("nested").unwrap() else {
        panic!("expected nested map");
    };
    assert_eq!(nested.0.len(), 3);
    assert_eq!(nested.0.capacity(), 3);
    let Value::Seq(list) = root.get("list").unwrap() else {
        panic!("expected seq");
    };
    assert_eq!(list.len(), 2);
    assert_eq!(list.capacity(), 2);

    let mut overgrown = Value::Map(Map::from(Vec::with_capacity(64)));
    if let Value::Map(m) = &mut overgrown {
        let mut s = String::with_capacity(128);
        s.push_str("hi");
        m.0.push(("k".into(), Value::Scalar(s)));
    }
    overgrown.shrink_to_fit();
    let Value::Map(m) = &overgrown else {
        panic!("expected map");
    };
    assert_eq!(m.0.capacity(), 1);
    let Value::Scalar(s) = &m.0[0].1 else {
        panic!("expected scalar");
    };
    assert_eq!(s.capacity(), 2);
}

#[test]
fn parse_meta_value_recovers_merge_conflicts_and_rejects_malformed_yaml() {
    // Fast path: valid .meta parses cleanly with recovered=false.
    let valid = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nTextureImporter:\n  isReadable: 1\n";
    let (val, recovered) = parse_meta_value_with_recovery(valid).unwrap();
    assert!(!recovered);
    assert_eq!(
        val.path("TextureImporter.isReadable").unwrap().as_i64(),
        Some(1)
    );

    // Standard 7-char conflict around guid: recovers first GUID as a guid-only map.
    let conflict_guid = concat!(
        "fileFormatVersion: 2\n",
        "<<<<<<< HEAD\n",
        "guid: 11111111111111111111111111111111\n",
        "=======\n",
        "guid: 22222222222222222222222222222222\n",
        ">>>>>>> branch\n",
        "ModelImporter:\n",
        "  meshes:\n",
        "    globalScale: 2\n",
    );
    let (val, recovered) = parse_meta_value_with_recovery(conflict_guid).unwrap();
    assert!(recovered);
    assert_eq!(val.get("fileFormatVersion").unwrap().as_str(), Some("2"));
    assert_eq!(
        val.get("guid").unwrap().as_str(),
        Some("11111111111111111111111111111111")
    );
    assert!(val.get("ModelImporter").is_none());

    // 8-char conflict markers with path suffix and CRLF + UTF-8 BOM.
    let conflict_8 = concat!(
        "\u{feff}fileFormatVersion: 2\r\n",
        "<<<<<<<< HEAD:Assets/Dir.meta\r\n",
        "guid: AABBCCDD00112233445566778899AABB\r\n",
        "========\r\n",
        "guid: 99999999999999999999999999999999\r\n",
        ">>>>>>>> main:Assets/Other.meta\r\n",
        "folderAsset: yes\r\n",
    );
    let (val, recovered) = parse_meta_value_with_recovery(conflict_8).unwrap();
    assert!(recovered);
    assert_eq!(
        val.get("guid").unwrap().as_str(),
        Some("aabbccdd00112233445566778899aabb")
    );

    // Conflict inside an importer section keeps an empty importer map (default settings, not guid-only).
    let conflict_body = concat!(
        "fileFormatVersion: 2\n",
        "guid: 33333333333333333333333333333333\n",
        "TextureImporter:\n",
        "  serializedVersion: 13\n",
        "<<<<<<< HEAD\n",
        "  isReadable: 1\n",
        "||||||| base\n",
        "  isReadable: 0\n",
        "=======\n",
        "  isReadable: 0\n",
        ">>>>>>> branch\n",
    );
    let (val, recovered) = parse_meta_value_with_recovery(conflict_body).unwrap();
    assert!(recovered);
    assert_eq!(
        val.get("guid").unwrap().as_str(),
        Some("33333333333333333333333333333333")
    );
    assert_eq!(
        val.get("TextureImporter")
            .unwrap()
            .as_map()
            .unwrap()
            .0
            .len(),
        0
    );

    // Controls: non-conflict malformed YAML and conflict without valid GUID still return Err.
    assert!(
        parse_meta_value(
            "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\n: [unclosed\n"
        )
        .is_err()
    );
    assert!(
        parse_meta_value(
            "fileFormatVersion: 2\n<<<<<<< HEAD\nguid: not-a-guid\n=======\n>>>>>>> branch\n"
        )
        .is_err()
    );
    assert!(!is_conflict_marker_line("<<<<<< short"));
    assert!(!is_conflict_marker_line("<<<<<<<nospace"));
    assert!(is_conflict_marker_line("<<<<<<< HEAD"));
    assert!(is_conflict_marker_line("========"));
    assert!(is_conflict_marker_line("||||||| base"));
}

#[test]
fn plain_scalar_continues_at_same_indent_in_indented_block_mapping() {
    // Matches Unity 6000.0.71f1: an indented mapping's plain scalar folds following lines at the
    // same indent when they contain no mapping `:` separator (e.g. `// @lint-ignore ...` lines
    // inserted inside TextureImporter platformSettings in `.meta` files).
    let meta = concat!(
        "fileFormatVersion: 2\n",
        "guid: a4bad31774d974484bf03b787388227c\n",
        "TextureImporter:\n",
        "  textureType: 8\n",
        "  platformSettings:\n",
        "  - serializedVersion: 3\n",
        "    buildTarget: DefaultTexturePlatform\n",
        "    // @lint-ignore LINT_RULE\n",
        "    maxTextureSize: 2048\n",
        "  spriteSheet:\n",
        "    spriteID: 5e97eb03825dee720800000000000000\n",
    );
    let value = parse_value(meta).unwrap();
    let settings = value
        .path("TextureImporter.platformSettings")
        .unwrap()
        .as_seq()
        .unwrap();
    assert_eq!(
        settings[0].get("buildTarget").unwrap().as_str(),
        Some("DefaultTexturePlatform // @lint-ignore LINT_RULE")
    );
    assert_eq!(
        settings[0].get("maxTextureSize").unwrap().as_i64(),
        Some(2048)
    );
    assert_eq!(
        value
            .path("TextureImporter.spriteSheet.spriteID")
            .unwrap()
            .as_str(),
        Some("5e97eb03825dee720800000000000000")
    );

    // Regular nested block mapping (not inside a sequence) behaves the same way, including a
    // wrapped bullet line without a `:` separator (measured in Unity 6000.0.71f1).
    let regular = "MonoBehaviour:\n  a: hello\n  // same-indent continuation\n  - bullet\n  b: world\n  n: 42\n";
    let value = parse_value(regular).unwrap();
    assert_eq!(
        value.path("MonoBehaviour.a").unwrap().as_str(),
        Some("hello // same-indent continuation - bullet")
    );
    assert_eq!(
        value.path("MonoBehaviour.b").unwrap().as_str(),
        Some("world")
    );
    assert_eq!(value.path("MonoBehaviour.n").unwrap().as_i64(), Some(42));

    // Controls (measured against Unity 6000.0.71f1):
    // 1. Column-0 lines never continue a plain scalar.
    assert!(parse_value("a: hello\n// root-level line\nb: world\n").is_err());
    // 2. Non-key lines after a flow value (not a plain scalar) are still rejected.
    assert!(
        parse_value("TextureImporter:\n  spritePivot: {x: 0.5, y: 0.5}\n  // comment\n  n: 1\n")
            .is_err()
    );
    // 3. Sequence items at the same indent remain distinct items.
    let seq = parse_value("items:\n  - first\n  - second\n").unwrap();
    let items = seq.get("items").unwrap().as_seq().unwrap();
    assert_eq!(items.len(), 2);
    assert_eq!(items[0].as_str(), Some("first"));
    assert_eq!(items[1].as_str(), Some("second"));
}
