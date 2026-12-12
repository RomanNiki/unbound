using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// A serialized ScriptableObject whose OnValidate rebuilds a serialized list with fresh entries
/// (clearing any NonSerialized fields) and whose OnEnable populates a NonSerialized runtime cache
/// from that list.
/// </summary>
public sealed class ValidatedLoadOrderAsset : ScriptableObject
{
    [Serializable]
    public sealed class Entry
    {
        public string key;
        [NonSerialized] public string cached;
    }

    public static List<string> SharedLog;

    public List<string> sourceKeys = new List<string>();
    public List<Entry> entries = new List<Entry>();

    void Record(string stage) => SharedLog?.Add($"{name}:{stage}");

    void OnValidate()
    {
        Record("OnValidate");
        entries.Clear();
        for (int i = 0; i < sourceKeys.Count; i++)
            entries.Add(new Entry { key = sourceKeys[i] });
    }

    void Awake() => Record("Awake");

    void OnEnable()
    {
        Record("OnEnable");
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e != null && !string.IsNullOrEmpty(e.key))
                e.cached = "resolved:" + e.key;
        }
    }
}
