using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Measures ScriptableObject callback order (OnValidate, Awake, OnEnable) and NonSerialized cache
/// survival across single-asset Resources.Load, Resources.UnloadAsset + reload, multi-object
/// .asset loading and sub-asset reload, and ScriptableObject.CreateInstance (control).
/// </summary>
public sealed class ScriptableLoadOrderProbe : MonoBehaviour
{
    readonly List<string> m_Lines = new List<string>();
    string m_Directory;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void StartProbe()
    {
        var dir = Environment.GetEnvironmentVariable("SCRIPTABLE_LOAD_ORDER_OUT");
        if (string.IsNullOrEmpty(dir)) return;
        var go = new GameObject("ScriptableLoadOrderProbe");
        DontDestroyOnLoad(go);
        var probe = go.AddComponent<ScriptableLoadOrderProbe>();
        probe.m_Directory = dir;
    }

    void Add(string key, object value)
    {
        string json = value is string s
            ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\""
            : value is bool b ? (b ? "true" : "false")
            : Convert.ToString(value, CultureInfo.InvariantCulture);
        m_Lines.Add("{\"k\": \"" + key + "\", \"v\": " + json + "}");
    }

    static string CachedAt(ValidatedLoadOrderAsset asset, int index) =>
        asset != null && asset.entries != null && index < asset.entries.Count && asset.entries[index] != null
            ? (asset.entries[index].cached ?? "<null>")
            : "<missing>";

    void Start()
    {
        // 1. Single-object ScriptableObject asset load from Resources.
        var log = new List<string>();
        ValidatedLoadOrderAsset.SharedLog = log;
        var single = Resources.Load<ValidatedLoadOrderAsset>("SingleAsset");
        Add("single.events", string.Join(",", log));
        Add("single.entryCount", single != null ? single.entries.Count : -1);
        Add("single.cached0", CachedAt(single, 0));
        Add("single.cached1", CachedAt(single, 1));
        Add("single.dirty", single != null && EditorUtility.IsDirty(single));

        // 2. Unload single-object asset and reload it from Resources.
        log.Clear();
        Resources.UnloadAsset(single);
        var reloaded = Resources.Load<ValidatedLoadOrderAsset>("SingleAsset");
        Add("reload.events", string.Join(",", log));
        Add("reload.cached0", CachedAt(reloaded, 0));
        Add("reload.cached1", CachedAt(reloaded, 1));

        // 3. Multi-object .asset (main + sub-asset ScriptableObject in one YAML file).
        log.Clear();
        var pair = Resources.LoadAll<ValidatedLoadOrderAsset>("PairAsset");
        ValidatedLoadOrderAsset pairMain = null;
        ValidatedLoadOrderAsset pairSub = null;
        for (int i = 0; i < pair.Length; i++)
        {
            if (pair[i].name == "PairAsset") pairMain = pair[i];
            else if (pair[i].name == "PairSub") pairSub = pair[i];
        }
        Add("pair.count", pair.Length);
        Add("pair.events", string.Join(",", log));
        Add("pair.main.cached0", CachedAt(pairMain, 0));
        Add("pair.sub.cached0", CachedAt(pairSub, 0));

        // 4. Unload individual sub-asset in shared file and reload it.
        log.Clear();
        Resources.UnloadAsset(pairSub);
        var pairAfter = Resources.LoadAll<ValidatedLoadOrderAsset>("PairAsset");
        ValidatedLoadOrderAsset pairSubReloaded = null;
        for (int i = 0; i < pairAfter.Length; i++)
            if (pairAfter[i].name == "PairSub") pairSubReloaded = pairAfter[i];
        Add("pair.reloadSub.events", string.Join(",", log));
        Add("pair.reloadSub.cached0", CachedAt(pairSubReloaded, 0));

        // 5. Control: in-memory ScriptableObject.CreateInstance runs Awake and OnEnable without OnValidate.
        log.Clear();
        var created = ScriptableObject.CreateInstance<ValidatedLoadOrderAsset>();
        Add("control.createInstance.events", string.Join(",", log));
        DestroyImmediate(created);

        ValidatedLoadOrderAsset.SharedLog = null;
        Add("complete", true);
        Directory.CreateDirectory(m_Directory);
        File.WriteAllLines(Path.Combine(m_Directory, "values.jsonl"), m_Lines);
        EditorApplication.Exit(0);
    }
}
