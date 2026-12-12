# ScriptableObject load callback order probe

Measures the callback order (`OnValidate`, `Awake`, `OnEnable`) when loading or reloading a
serialized `ScriptableObject` asset in Editor Play mode (`Assets/Scripts/ScriptableLoadOrderProbe.cs`
and `Assets/Scripts/ValidatedLoadOrderAsset.cs`).

`ValidatedLoadOrderAsset.OnValidate` rebuilds its serialized `entries` list with fresh instances
(clearing `[NonSerialized]` fields), and `OnEnable` initializes each entry's `[NonSerialized]`
`cached` value from `entries`. The probe checks:

- Single-object `Resources.Load<ValidatedLoadOrderAsset>("SingleAsset")` (`single.*`)
- `Resources.UnloadAsset` followed by reload (`reload.*`)
- Multi-object `.asset` containing a main and sub-asset `ScriptableObject` (`pair.*`), plus
  individual sub-asset unload and reload (`pair.reloadSub.*`)
- Control: `ScriptableObject.CreateInstance<ValidatedLoadOrderAsset>()` (`control.createInstance.*`),
  which runs `Awake` and `OnEnable` without `OnValidate`.

Matches the Unity 6000.0.71f1 Editor (two identical batch captures):

    python3 tests/projects/scriptableloadorder/run.py record --label a
    python3 tests/projects/scriptableloadorder/run.py record --label b
    python3 tests/projects/scriptableloadorder/run.py publish a b
    python3 tests/projects/scriptableloadorder/run.py gate
