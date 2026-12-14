using System;
using System.Collections.Generic;
using System.Reflection;
using Unbound.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>Menu item descriptor returned by <see cref="Menu.GetMenuItems"/> (matches Unity
    /// 6000.0.71f1, <c>tests/projects/editorsnapmenu</c> <c>smi.*</c> and <c>menu.getItems.*</c>).</summary>
    internal partial struct ScriptingMenuItem
    {
        string m_Path;
        bool m_IsSeparator;
        int m_Priority;

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.ScriptingMenuItem." + member);
            return false;
        }

        public string path => Measured(nameof(path)) ? m_Path : default;
        public bool isSeparator => Measured(nameof(isSeparator)) && m_IsSeparator;
        public int priority => Measured(nameof(priority)) ? m_Priority : default;

        public ScriptingMenuItem(string path, int priority = -1, bool isSeparator = false)
        {
            if (!Measured("ctor"))
            {
                m_Path = default;
                m_Priority = default;
                m_IsSeparator = default;
                return;
            }
            m_Path = path;
            m_Priority = priority;
            m_IsSeparator = isSeparator;
        }
    }

    public sealed partial class Menu
    {
        sealed class Item
        {
            internal string Path;
            internal Action Execute;
            internal Func<bool> Validate;
            internal bool Checked;
            internal bool Supported = true;
            internal bool Builtin;
            internal bool PlayMenuBuiltin;
            internal bool IsSubmenu;
            internal bool IsSeparator;
            internal int Priority = 1000;
            internal bool HasPriority;
            internal int Sequence;
            internal string Hotkey = "";
            internal string DefaultHotkey = "";
            internal bool PendingEmbeddedHotkey;
            internal List<Item> Children;
        }

        static Dictionary<string, Item> s_Items = new Dictionary<string, Item>(StringComparer.Ordinal);
        static Item s_Root = CreateRoot();
        static int s_NextSequence;
        static object s_Assemblies;
        static int s_Generation = -1;
        static int s_AssemblyCount;
        static bool s_BuiltinsMeasured;

        static Item CreateRoot() => new Item { Path = "", IsSubmenu = true, Children = new List<Item>() };

        internal static void Clear()
        {
            s_Items.Clear();
            s_Root = CreateRoot();
            s_NextSequence = 0;
            s_Assemblies = null;
            s_Generation = -1;
            s_AssemblyCount = 0;
            s_BuiltinsMeasured = false;
        }
        internal static event Action menuChanged;

        static bool SnapMenuMeasured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.Menu." + member);
            return false;
        }

        static bool TryFindItem(string menuPath, out Item item)
        {
            item = null;
            if (string.IsNullOrEmpty(menuPath)) return false;
            if (!Compat.EditorSnapMenuMeasured)
                return s_Items.TryGetValue(menuPath, out item);
            if (s_Items.TryGetValue(menuPath, out item) && !item.PendingEmbeddedHotkey) return true;
            string normalized = NormalizeItemPath(menuPath);
            if (string.Equals(normalized, menuPath, StringComparison.Ordinal))
            {
                item = null;
                return false;
            }
            if (s_Items.TryGetValue(normalized, out item) && !item.IsSubmenu && !item.PendingEmbeddedHotkey)
                return true;
            item = null;
            return false;
        }

        /// <summary>Whether <paramref name="menuPath"/> is a component/object context menu
        /// (<c>CONTEXT/...</c>), whose command and validation methods expect a target
        /// <see cref="MenuCommand.context"/> when opened on an object rather than eager
        /// menu-bar validation.</summary>
        internal static bool IsContextMenuPath(string menuPath)
        {
            if (string.IsNullOrEmpty(menuPath)) return false;
            var trimmed = menuPath.AsSpan().TrimStart('/');
            return trimmed.StartsWith("CONTEXT/".AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether <paramref name="menuPath"/> belongs to an internal menu root
        /// (<c>internal:...</c> or <c>internal/...</c>) not shown in the top menu bar.</summary>
        internal static bool IsInternalMenuPath(string menuPath)
        {
            if (string.IsNullOrEmpty(menuPath)) return false;
            var trimmed = menuPath.AsSpan().TrimStart('/');
            return trimmed.StartsWith("internal:".AsSpan(), StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("internal/".AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        public static void SetChecked(string menuPath, bool isChecked)
        {
            MainThreadCheck.Check("SetChecked");
            EnsureItems();
            if (TryFindItem(menuPath, out var item)) item.Checked = isChecked;
        }
        public static bool GetChecked(string menuPath)
        {
            MainThreadCheck.Check("GetChecked");
            EnsureItems();
            return TryFindItem(menuPath, out var item) && item.Checked;
        }
        public static bool GetEnabled(string menuPath)
        {
            MainThreadCheck.Check("GetEnabled");
            EnsureItems();
            if (!TryFindItem(menuPath, out var item)) return false;
            return Enabled(item);
        }
        static bool Enabled(Item item)
        {
            if (item.PlayMenuBuiltin)
            {
                if (!(Compat.EditorPlayMenusMeasured && EditorSession.IsPlaying))
                {
                    Stubs.NotImplemented("Built-in menu availability outside the measured Play-mode profile");
                    return false;
                }
            }
            else if (!item.Builtin && !item.Supported)
            {
                Stubs.NotImplemented("Menu commands with this method signature");
                return false;
            }
            try { return item.Validate?.Invoke() ?? true; }
            catch (TargetInvocationException error) { UnityEngine.Debug.LogException(error.InnerException ?? error); return false; }
            catch (Exception error) { UnityEngine.Debug.LogException(error); return false; }
        }
        internal static bool TryExecute(string path, out bool result)
        {
            EnsureItems();
            if (Compat.EditorSnapMenuMeasured)
                FlushPendingEmbeddedHotkeys();
            result = false;
            if (!TryFindItem(path, out var item) || item.Execute == null) return false;
            if (!Enabled(item)) return true;
            item.Execute();
            result = true;
            return true;
        }
        internal static void AddMenuItem(string name, string shortcut, bool @checked, int priority, Action execute, Func<bool> validate)
        {
            MainThreadCheck.Check("AddMenuItem");
            EnsureItems();
            if (string.IsNullOrEmpty(name)) return;
            bool measured = Compat.EditorSnapMenuMeasured;
            bool hasEmbeddedHotkey = measured && string.IsNullOrEmpty(shortcut) && FindLeafHotkeyStartIndex(name) < name.Length;
            string key = !measured ? name : (hasEmbeddedHotkey ? name : NormalizeItemPath(name));
            string hk = !string.IsNullOrEmpty(shortcut) ? shortcut : string.Empty;
            if (s_Items.TryGetValue(key, out var existing))
            {
                if (existing.IsSubmenu)
                {
                    existing.IsSubmenu = false;
                    existing.Execute = execute;
                    existing.Validate = validate;
                    existing.Checked = @checked;
                    existing.Priority = priority;
                    existing.HasPriority = true;
                    existing.Hotkey = hk;
                    existing.DefaultHotkey = hk;
                    existing.PendingEmbeddedHotkey = hasEmbeddedHotkey;
                    AddParents(key, priority, s_Items, s_Root);
                }
                else
                {
                    existing.Checked = @checked;
                }
                return;
            }
            var parent = AddParents(key, priority, s_Items, s_Root);
            var item = new Item
            {
                Path = key,
                Execute = execute,
                Validate = validate,
                Checked = @checked,
                Priority = priority,
                HasPriority = true,
                Sequence = s_NextSequence++,
                Hotkey = hk,
                DefaultHotkey = hk,
                PendingEmbeddedHotkey = hasEmbeddedHotkey,
            };
            s_Items[key] = item;
            parent.Children.Add(item);
        }
        internal static void RemoveMenuItem(string name)
        {
            MainThreadCheck.Check("RemoveMenuItem");
            EnsureItems();
            if (name == null) return;
            if (!RemoveByPrefix(name) && Compat.EditorSnapMenuMeasured)
            {
                string normalized = NormalizeItemPath(name);
                if (!string.Equals(normalized, name, StringComparison.Ordinal)
                    && s_Items.TryGetValue(normalized, out var item) && !item.IsSubmenu)
                    RemoveByPrefix(normalized);
            }
        }

        static bool RemoveByPrefix(string target)
        {
            var removed = new List<string>();
            foreach (var path in s_Items.Keys)
                if (path == target || path.StartsWith(target + "/", StringComparison.Ordinal)) removed.Add(path);
            foreach (var path in removed) s_Items.Remove(path);
            bool removedChildren = RemoveChildrenByPrefix(s_Root, target);
            return removed.Count > 0 || removedChildren;
        }

        static bool RemoveChildrenByPrefix(Item parent, string target)
        {
            if (parent.Children == null) return false;
            bool removedAny = false;
            for (int i = parent.Children.Count - 1; i >= 0; i--)
            {
                var child = parent.Children[i];
                if (child.Path == target || child.Path.StartsWith(target + "/", StringComparison.Ordinal))
                {
                    parent.Children.RemoveAt(i);
                    removedAny = true;
                }
                else if (child.Children != null)
                {
                    if (RemoveChildrenByPrefix(child, target)) removedAny = true;
                }
            }
            return removedAny;
        }

        static void FlushPendingEmbeddedHotkeys()
        {
            List<Item> pending = null;
            foreach (var item in s_Items.Values)
            {
                if (item.PendingEmbeddedHotkey)
                {
                    pending ??= new List<Item>();
                    pending.Add(item);
                }
            }
            if (pending == null) return;
            foreach (var item in pending)
            {
                string raw = item.Path;
                if (FindLeafHotkeyStartIndex(raw) >= raw.Length)
                {
                    item.PendingEmbeddedHotkey = false;
                    continue;
                }
                string normalized = NormalizeItemPath(raw);
                string hk = ExtractHotkey(raw);
                s_Items.Remove(raw);
                item.PendingEmbeddedHotkey = false;
                if (s_Items.TryGetValue(normalized, out var existing))
                {
                    RemoveItemInstance(s_Root, item);
                    if (existing.IsSubmenu)
                    {
                        existing.IsSubmenu = false;
                        existing.Execute = item.Execute;
                        existing.Validate = item.Validate;
                        existing.Checked = item.Checked;
                        existing.Supported = item.Supported;
                        existing.Priority = item.Priority;
                        existing.HasPriority = item.HasPriority;
                        existing.Hotkey = hk;
                        existing.DefaultHotkey = hk;
                        AddParents(normalized, item.Priority, s_Items, s_Root);
                    }
                    if (item.Children != null && item.Children.Count > 0)
                    {
                        existing.Children ??= new List<Item>();
                        existing.Children.AddRange(item.Children);
                    }
                    continue;
                }
                item.Path = normalized;
                item.Hotkey = hk;
                item.DefaultHotkey = hk;
                s_Items[normalized] = item;
            }
        }

        static bool RemoveItemInstance(Item parent, Item target)
        {
            if (parent.Children == null) return false;
            if (parent.Children.Remove(target)) return true;
            for (int i = 0; i < parent.Children.Count; i++)
                if (RemoveItemInstance(parent.Children[i], target)) return true;
            return false;
        }

        internal static void AddSeparator(string name, int priority)
        {
            if (!SnapMenuMeasured(nameof(AddSeparator))) return;
            MainThreadCheck.Check("AddSeparator");
            EnsureItems();
            if (string.IsNullOrEmpty(name)) return;
            string trimmed = name.TrimEnd('/');
            if (trimmed.Length == 0) return;
            var parent = AddParents(trimmed + "/_", priority, s_Items, s_Root);
            parent.Children.Add(new Item
            {
                Path = trimmed,
                IsSeparator = true,
                Priority = priority,
                HasPriority = true,
                Sequence = s_NextSequence++,
            });
        }

        internal static void RebuildAllMenus()
        {
            if (!SnapMenuMeasured(nameof(RebuildAllMenus))) return;
            MainThreadCheck.Check("RebuildAllMenus");
            s_Assemblies = null;
            EnsureItems();
            menuChanged?.Invoke();
        }

        internal static bool MenuItemExists(string menuPath)
        {
            if (!SnapMenuMeasured(nameof(MenuItemExists))) return false;
            MainThreadCheck.Check("MenuItemExists");
            if (string.IsNullOrEmpty(menuPath)) return false;
            EnsureItems();
            return TryFindItem(menuPath, out _);
        }

        internal static int FindHotkeyStartIndex(string menuPath)
        {
            if (!SnapMenuMeasured(nameof(FindHotkeyStartIndex))) return 0;
            MainThreadCheck.Check("FindHotkeyStartIndex");
            return FindHotkeyStartIndexUnchecked(menuPath);
        }

        internal static string GetHotkey(string menuPath)
        {
            if (!SnapMenuMeasured(nameof(GetHotkey))) return null;
            MainThreadCheck.Check("GetHotkey");
            if (string.IsNullOrEmpty(menuPath)) return string.Empty;
            EnsureItems();
            return TryFindItem(menuPath, out var item) ? (item.Hotkey ?? string.Empty) : string.Empty;
        }

        internal static void SetHotkey(string menuPath, string hotkey)
        {
            if (!SnapMenuMeasured(nameof(SetHotkey))) return;
            MainThreadCheck.Check("SetHotkey");
            if (string.IsNullOrEmpty(menuPath)) return;
            EnsureItems();
            if (TryFindItem(menuPath, out var item))
                item.Hotkey = hotkey ?? string.Empty;
        }

        internal static string[] ExtractSubmenus(string menuPath)
        {
            if (!SnapMenuMeasured(nameof(ExtractSubmenus))) return Array.Empty<string>();
            var items = GetMenuItems(menuPath, false, false);
            var paths = new string[items.Length];
            for (int i = 0; i < paths.Length; i++) paths[i] = items[i].path;
            return paths;
        }

        internal static ScriptingMenuItem[] GetMenuItems(string menuPath, bool includeSeparators, bool localized)
        {
            if (!SnapMenuMeasured(nameof(GetMenuItems))) return Array.Empty<ScriptingMenuItem>();
            MainThreadCheck.Check("GetMenuItems");
            EnsureItems();
            FlushPendingEmbeddedHotkeys();
            if (menuPath == null) return Array.Empty<ScriptingMenuItem>();
            string trimmed = menuPath.TrimEnd('/');
            Item startNode;
            if (trimmed.Length == 0)
            {
                startNode = s_Root;
            }
            else if (!s_Items.TryGetValue(trimmed, out startNode) || startNode.Children == null)
            {
                return Array.Empty<ScriptingMenuItem>();
            }
            var results = new List<ScriptingMenuItem>();
            CollectMenuItems(startNode, includeSeparators, results);
            return results.ToArray();
        }

        static void CollectMenuItems(Item parent, bool includeSeparators, List<ScriptingMenuItem> results)
        {
            if (parent.Children == null || parent.Children.Count == 0) return;
            var sorted = new List<Item>(parent.Children);
            sorted.Sort(CompareItems);
            for (int i = 0; i < sorted.Count; i++)
            {
                var child = sorted[i];
                if (child.IsSeparator)
                {
                    if (includeSeparators)
                        results.Add(new ScriptingMenuItem(child.Path, child.Priority, isSeparator: true));
                }
                else if (child.IsSubmenu)
                {
                    if (child.Children != null && child.Children.Count > 0)
                    {
                        int headerIndex = results.Count;
                        if (includeSeparators)
                            results.Add(new ScriptingMenuItem(child.Path, child.Priority, isSeparator: true));
                        int beforeChildren = results.Count;
                        CollectMenuItems(child, includeSeparators, results);
                        if (includeSeparators && results.Count == beforeChildren)
                            results.RemoveAt(headerIndex);
                    }
                }
                else
                {
                    results.Add(new ScriptingMenuItem(child.Path, child.Priority, isSeparator: false));
                    if (child.Children != null && child.Children.Count > 0)
                        CollectMenuItems(child, includeSeparators, results);
                }
            }
        }

        static int CompareItems(Item a, Item b)
        {
            int c = a.Priority.CompareTo(b.Priority);
            return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
        }

        internal static void GetMenuItemDefaultShortcuts(List<string> outItemNames, List<string> outItemDefaultShortcuts)
        {
            if (!SnapMenuMeasured(nameof(GetMenuItemDefaultShortcuts))) return;
            MainThreadCheck.Check("GetMenuItemDefaultShortcuts");
            if (outItemNames == null || outItemDefaultShortcuts == null)
                throw new NullReferenceException();
            EnsureItems();
            FlushPendingEmbeddedHotkeys();
            outItemNames.Clear();
            outItemDefaultShortcuts.Clear();
            CollectDefaultShortcuts(s_Root, outItemNames, outItemDefaultShortcuts);
        }

        static void CollectDefaultShortcuts(Item parent, List<string> outNames, List<string> outShortcuts)
        {
            if (parent.Children == null || parent.Children.Count == 0) return;
            var sorted = new List<Item>(parent.Children);
            sorted.Sort(CompareItems);
            for (int i = 0; i < sorted.Count; i++)
            {
                var child = sorted[i];
                if (child.IsSeparator) continue;
                if (child.IsSubmenu)
                {
                    CollectDefaultShortcuts(child, outNames, outShortcuts);
                }
                else
                {
                    outNames.Add(child.Path);
                    outShortcuts.Add(child.DefaultHotkey ?? string.Empty);
                    if (child.Children != null && child.Children.Count > 0)
                        CollectDefaultShortcuts(child, outNames, outShortcuts);
                }
            }
        }

        static Item AddParents(string path, int childPriority, Dictionary<string, Item> items, Item root)
        {
            Item current = root;
            int slash = path.IndexOf('/');
            while (slash >= 0)
            {
                string parentPath = path.Substring(0, slash);
                if (!items.TryGetValue(parentPath, out var existing))
                {
                    existing = new Item
                    {
                        Path = parentPath,
                        IsSubmenu = true,
                        Priority = childPriority,
                        HasPriority = true,
                        Sequence = s_NextSequence++,
                        Children = new List<Item>(),
                    };
                    items[parentPath] = existing;
                    current.Children ??= new List<Item>();
                    current.Children.Add(existing);
                }
                else if (existing.IsSubmenu)
                {
                    existing.Children ??= new List<Item>();
                    if (!existing.HasPriority || childPriority < existing.Priority)
                    {
                        existing.Priority = childPriority;
                        existing.HasPriority = true;
                    }
                }
                current = existing;
                slash = path.IndexOf('/', slash + 1);
            }
            current.Children ??= new List<Item>();
            return current;
        }

        static void EnsureItems()
        {
            var assemblies = GameDomain.Assemblies();
            bool builtinsMeasured = Compat.EditorMenusEventsMeasured;
            if (ReferenceEquals(assemblies, s_Assemblies) && s_Generation == GameDomain.Generation && s_AssemblyCount == assemblies.Count && s_BuiltinsMeasured == builtinsMeasured) return;
            var items = new Dictionary<string, Item>(StringComparer.Ordinal);
            var root = CreateRoot();
            s_NextSequence = 0;

            void AddBuiltin(string builtinPath, Action execute = null, Func<bool> validate = null, string hotkey = "", int priority = 1000, bool playMenu = false)
            {
                var parent = AddParents(builtinPath, priority, items, root);
                var bi = new Item
                {
                    Path = builtinPath,
                    Builtin = true,
                    PlayMenuBuiltin = playMenu,
                    Execute = execute,
                    Validate = validate,
                    Hotkey = hotkey,
                    DefaultHotkey = hotkey,
                    Priority = priority,
                    HasPriority = true,
                    Sequence = s_NextSequence++,
                };
                items.Add(builtinPath, bi);
                parent.Children.Add(bi);
            }

            if (builtinsMeasured)
            {
                AddBuiltin("Edit/Play", () => EditorApplication.TogglePlaying(), hotkey: "%p", playMenu: true);
                AddBuiltin("Edit/Pause", () => EditorApplication.isPaused = !EditorApplication.isPaused, hotkey: "%#p", playMenu: true);
                AddBuiltin("Edit/Step", () => EditorApplication.Step(), hotkey: "%&p", playMenu: true);
                RegisterMeasuredBuiltins(AddBuiltin);
            }
            else
            {
                AddBuiltin("Edit/Play", playMenu: true);
                AddBuiltin("Edit/Pause", playMenu: true);
                AddBuiltin("Edit/Step", playMenu: true);
            }

            var validators = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
            var commands = new Dictionary<string, (MethodInfo Method, int Priority)>(StringComparer.Ordinal);
            foreach (var method in TypeCache.GetMethodsWithAttribute<MenuItem>())
                foreach (MenuItem annotation in method.GetCustomAttributes(typeof(MenuItem), true))
                {
                    if (!method.IsStatic || method.ContainsGenericParameters || annotation.menuItem == null) continue;
                    if (annotation.validate)
                    {
                        if (!validators.ContainsKey(annotation.menuItem)) validators.Add(annotation.menuItem, method);
                    }
                    else
                    {
                        if (!commands.ContainsKey(annotation.menuItem)) commands.Add(annotation.menuItem, (method, annotation.priority));
                    }
                }
            foreach (var command in commands)
            {
                string path = NormalizeItemPath(command.Key);
                string hk = ExtractHotkey(command.Key);
                int priority = command.Value.Priority;
                var parent = AddParents(path, priority, items, root);
                var item = new Item
                {
                    Path = path,
                    Priority = priority,
                    HasPriority = true,
                    Sequence = s_NextSequence++,
                    Hotkey = hk,
                    DefaultHotkey = hk,
                };
                var method = command.Value.Method;
                item.Supported = TakesCommand(method, out bool withCommand);
                if (item.Supported)
                {
                    try
                    {
                        if (withCommand)
                        {
                            if (method.ReturnType == typeof(void))
                            {
                                var run = method.CreateDelegate<Action<MenuCommand>>();
                                item.Execute = () => run(PathCommand());
                            }
                            else item.Execute = () => method.Invoke(null, new object[] { PathCommand() });
                        }
                        else item.Execute = method.ReturnType == typeof(void) ? method.CreateDelegate<Action>() : () => method.Invoke(null, null);
                    }
                    catch (ArgumentException error) { item.Supported = false; UnityEngine.Debug.LogWarning(error.Message); }
                }
                if (validators.TryGetValue(command.Key, out var validator)
                    && TakesCommand(validator, out bool validatorWithCommand) && validator.ReturnType == typeof(bool))
                {
                    try
                    {
                        if (validatorWithCommand)
                        {
                            var validate = validator.CreateDelegate<Func<MenuCommand, bool>>();
                            item.Validate = () => validate(PathCommand());
                        }
                        else item.Validate = validator.CreateDelegate<Func<bool>>();
                    }
                    catch (ArgumentException error) { item.Supported = false; UnityEngine.Debug.LogWarning(error.Message); }
                }
                if (items.TryGetValue(path, out var prev))
                {
                    // Built-in commands keep their original execute handler when a project [MenuItem]
                    // registers the same path; a validator without a built-in validator attaches to it
                    // (matches Unity 6000.0.71f1, tests/projects/editormenusevents menu.override.static).
                    if (builtinsMeasured && prev.Builtin)
                    {
                        if (prev.Validate == null && item.Validate != null)
                            prev.Validate = item.Validate;
                        continue;
                    }
                    if (prev.Children != null && prev.Children.Count > 0)
                        item.Children = prev.Children;
                    parent.Children.Remove(prev);
                }
                items[path] = item;
                parent.Children.Add(item);
            }
            s_Items = items;
            s_Root = root;
            s_Assemblies = assemblies;
            s_Generation = GameDomain.Generation;
            s_AssemblyCount = assemblies.Count;
            s_BuiltinsMeasured = builtinsMeasured;
        }

        delegate void BuiltinAdder(string path, Action execute = null, Func<bool> validate = null, string hotkey = "", int priority = 1000, bool playMenu = false);

        /// <summary>Built-in Editor menu items measured on Unity 6000.0.71f1
        /// (tests/projects/editormenusevents).</summary>
        static void RegisterMeasuredBuiltins(BuiltinAdder add)
        {
            static void PlaceNew(GameObject go, GameObject parent = null) => ObjectFactory.PlaceGameObject(go, parent);

            static void CreatePrimitive(PrimitiveType type)
            {
                var go = ObjectFactory.CreatePrimitive(type);
                go.name = type.ToString();
                PlaceNew(go);
            }

            static void CreateLight(string name, LightType type, LightShadows? shadows = null, Vector3? localEuler = null)
            {
                var go = ObjectFactory.CreateGameObject(name, typeof(Light));
                var light = go.GetComponent<Light>();
                light.type = type;
                if (shadows.HasValue) light.shadows = shadows.Value;
                if (localEuler.HasValue) go.transform.localEulerAngles = localEuler.Value;
                PlaceNew(go);
            }

            static bool ValidateCreateEmptyParent()
            {
                var gos = Selection.gameObjects;
                if (gos == null || gos.Length == 0) return false;
                if (gos[0] == null || EditorUtility.IsPersistent(gos[0])) return false;
                var scene = gos[0].scene;
                var parent = gos[0].transform.parent;
                for (int i = 1; i < gos.Length; i++)
                {
                    if (gos[i] == null || EditorUtility.IsPersistent(gos[i]) || gos[i].transform.parent != parent || gos[i].scene != scene)
                        return false;
                }
                return true;
            }

            static void CreateEmptyParent()
            {
                var selected = Selection.transforms;
                var ordered = new List<Transform>(selected.Length);
                for (int i = 0; i < selected.Length; i++)
                    if (selected[i] != null) ordered.Add(selected[i]);
                ordered.Sort((a, b) => a.GetSiblingIndex().CompareTo(b.GetSiblingIndex()));

                if (Selection.activeGameObject == null && Selection.gameObjects is { Length: > 0 } gos)
                    Selection.activeGameObject = gos[0];
                var activeTransform = Selection.activeTransform;
                GameObject sharedParent = activeTransform != null && activeTransform.parent != null
                    ? activeTransform.parent.gameObject
                    : null;

                var parentGo = ObjectFactory.CreateGameObject("GameObject");
                PlaceNew(parentGo, sharedParent);
                if (activeTransform != null)
                    parentGo.transform.position = activeTransform.position;
                if (sharedParent == null && activeTransform != null && parentGo.scene != activeTransform.gameObject.scene)
                    Undo.MoveGameObjectToScene(parentGo, activeTransform.gameObject.scene, "Move To Scene");
                if (sharedParent == null && activeTransform == null)
                    parentGo.transform.SetAsLastSibling();
                else if (activeTransform != null)
                    parentGo.transform.SetSiblingIndex(activeTransform.GetSiblingIndex() + 1);

                for (int i = 0; i < ordered.Count; i++)
                {
                    Undo.SetTransformParent(ordered[i], parentGo.transform, "Reparenting");
                    ordered[i].SetAsLastSibling();
                }
            }

            // GameObject creation menus
            add("GameObject/Create Empty", () => PlaceNew(ObjectFactory.CreateGameObject("GameObject")), hotkey: "%#n", priority: 0);
            add("GameObject/Create Empty Child", () =>
            {
                var sel = Selection.activeGameObject;
                var parent = sel != null && !EditorUtility.IsPersistent(sel) ? sel : null;
                PlaceNew(ObjectFactory.CreateGameObject("GameObject"), parent);
            }, hotkey: "&#n", priority: 0);
            add("GameObject/Create Empty Parent", CreateEmptyParent, ValidateCreateEmptyParent, hotkey: "%#g", priority: 0);

            add("GameObject/3D Object/Cube", () => CreatePrimitive(PrimitiveType.Cube), priority: 1);
            add("GameObject/3D Object/Sphere", () => CreatePrimitive(PrimitiveType.Sphere), priority: 2);
            add("GameObject/3D Object/Capsule", () => CreatePrimitive(PrimitiveType.Capsule), priority: 3);
            add("GameObject/3D Object/Cylinder", () => CreatePrimitive(PrimitiveType.Cylinder), priority: 4);
            add("GameObject/3D Object/Plane", () => CreatePrimitive(PrimitiveType.Plane), priority: 5);
            add("GameObject/3D Object/Quad", () => CreatePrimitive(PrimitiveType.Quad), priority: 6);

            add("GameObject/Camera", () => PlaceNew(ObjectFactory.CreateGameObject("Camera", typeof(Camera), typeof(AudioListener))), priority: 11);

            add("GameObject/Light/Directional Light", () => CreateLight("Directional Light", LightType.Directional, localEuler: new Vector3(50f, -30f, 0f)), priority: 1);
            add("GameObject/Light/Point Light", () => CreateLight("Point Light", LightType.Point), priority: 2);
            add("GameObject/Light/Spot Light", () => CreateLight("Spot Light", LightType.Spot, localEuler: new Vector3(90f, 0f, 0f)), priority: 3);
            add("GameObject/Light/Area Light", () => CreateLight("Area Light", LightType.Rectangle, LightShadows.Soft, new Vector3(90f, 0f, 0f)), priority: 4);

            add("GameObject/Audio/Audio Source", () => PlaceNew(ObjectFactory.CreateGameObject("Audio Source", typeof(AudioSource))), priority: 1);
            add("GameObject/Audio/Audio Reverb Zone", () => PlaceNew(ObjectFactory.CreateGameObject("Audio Reverb Zone", typeof(AudioReverbZone))), priority: 2);

            // Edit menus
            add("Edit/Undo", () => Undo.PerformUndo(), () => Undo.HasUndo(), hotkey: "%z", priority: 10);
            add("Edit/Redo", () => Undo.PerformRedo(), () => Undo.HasRedo(), hotkey: "%y", priority: 20);
            // Key-window commands: Unity dispatches these to the active key GUIView; without an open
            // Hierarchy/Project key window they validate true and return true as no-ops (measured in
            // tests/projects/editormenusevents menu.edit.keyWindowCmds).
            add("Edit/Select All", () => { }, hotkey: "%a", priority: 30);
            add("Edit/Deselect All", () => { }, hotkey: "#d", priority: 31);
            add("Edit/Duplicate", () => { }, hotkey: "%d", priority: 32);
            add("Edit/Delete", () => { }, priority: 33);

            // Assets & File menus
            add("Assets/Refresh", () => AssetDatabase.Refresh(), hotkey: "%r", priority: 40);
            add("File/Save", () =>
            {
                if (!Application.isPlaying) EditorSceneManager.SaveOpenScenes();
                EditorApplication.Internal_FileMenuSaved();
            }, hotkey: "%s", priority: 170);
            add("File/Save Project", () => AssetDatabase.SaveAssets(), priority: 175);
        }
        /// <summary>Whether a menu method has a signature the registry runs: no parameters, or one
        /// MenuCommand (<paramref name="withCommand"/>).</summary>
        static bool TakesCommand(MethodInfo method, out bool withCommand)
        {
            var parameters = method.GetParameters();
            withCommand = parameters.Length == 1 && parameters[0].ParameterType == typeof(MenuCommand);
            return parameters.Length == 0 || withCommand;
        }

        /// <summary>The command a method run by its menu path receives: no context, user data 0
        /// (tests/projects/menucommand), a new one each call.</summary>
        static MenuCommand PathCommand() => new MenuCommand(null, 0);

        static int FindHotkeyStartIndexUnchecked(string menuPath)
        {
            if (string.IsNullOrEmpty(menuPath)) return 0;
            int end = menuPath.Length;
            while (end > 0 && menuPath[end - 1] == ' ') end--;
            int space = end > 0 ? menuPath.LastIndexOf(' ', end - 1) : -1;
            if (space >= 0 && space + 1 < end && "_%#&^".IndexOf(menuPath[space + 1]) >= 0)
                return space + 1;
            return menuPath.Length;
        }

        static int FindLeafHotkeyStartIndex(string menuPath)
        {
            if (string.IsNullOrEmpty(menuPath)) return 0;
            int start = FindHotkeyStartIndexUnchecked(menuPath);
            return start < menuPath.Length && start > menuPath.LastIndexOf('/') ? start : menuPath.Length;
        }

        static string ExtractHotkey(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int start = FindLeafHotkeyStartIndex(name);
            if (start >= name.Length) return string.Empty;
            int end = name.Length;
            while (end > start && name[end - 1] == ' ') end--;
            return name.Substring(start, end - start);
        }

        internal static string NormalizeItemPath(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            if (!Compat.EditorSnapMenuMeasured)
            {
                int space = name.LastIndexOf(' ');
                if (space >= 0 && space + 1 < name.Length && "_%#&".IndexOf(name[space + 1]) >= 0)
                    return name.Substring(0, space);
                return name;
            }
            int start = FindLeafHotkeyStartIndex(name);
            return start < name.Length ? name.Substring(0, start - 1) : name;
        }

        // Binary FFI modifier flags shared with unbound-runtime / unbound-editor-ui.
        internal const byte ShortcutModCommand = 0x01; // % (Ctrl on Win/Linux, Cmd on macOS)
        internal const byte ShortcutModShift = 0x02;   // #
        internal const byte ShortcutModAlt = 0x04;     // &
        internal const byte ShortcutModCtrl = 0x08;    // ^

        /// <summary>Evaluates menu item enabled state for Editor GUI discovery without triggering
        /// unmeasured Play-mode built-in stubs in Edit Mode.</summary>
        internal static bool GetEnabledForGui(string menuPath)
        {
            MainThreadCheck.Check("GetEnabled");
            EnsureItems();
            if (!TryFindItem(menuPath, out var item)) return false;
            if (item.PlayMenuBuiltin && !EditorSession.IsPlaying)
                return string.Equals(item.Path, "Edit/Play", StringComparison.Ordinal);
            return Enabled(item);
        }

        /// <summary>Reads internal menu metadata without triggering unmeasured-release stubs.</summary>
        internal static bool TryGetItemMetaInternal(string menuPath, out string hotkey, out bool isBuiltin)
        {
            hotkey = string.Empty;
            isBuiltin = false;
            if (string.IsNullOrEmpty(menuPath)) return false;
            EnsureItems();
            if (Compat.EditorSnapMenuMeasured)
                FlushPendingEmbeddedHotkeys();
            if (s_Items.TryGetValue(menuPath, out var item))
            {
                hotkey = item.Hotkey ?? string.Empty;
                isBuiltin = item.Builtin;
                return true;
            }
            string normalized = NormalizeItemPath(menuPath);
            if (!string.Equals(normalized, menuPath, StringComparison.Ordinal)
                && s_Items.TryGetValue(normalized, out item))
            {
                hotkey = item.Hotkey ?? string.Empty;
                isBuiltin = item.Builtin;
                return true;
            }
            return false;
        }

        /// <summary>Returns the clean leaf display label for a menu path (stripped of any trailing shortcut suffix).</summary>
        internal static string GetDisplayLabel(string menuPath)
        {
            if (string.IsNullOrEmpty(menuPath)) return string.Empty;
            string normalized = NormalizeItemPath(menuPath);
            int slash = normalized.LastIndexOf('/');
            return slash >= 0 && slash + 1 < normalized.Length ? normalized.Substring(slash + 1) : normalized;
        }

        /// <summary>Parses a Unity <c>[MenuItem]</c> trailing shortcut token (e.g. <c>%#k</c>, <c>_g</c>,
        /// <c>&amp;F5</c>, <c>%LEFT</c>, <c>#SPACE</c>) into stable binary modifier flags and key code.</summary>
        internal static bool TryParseMenuShortcut(string rawHotkey, out byte modifiers, out ushort keyCode)
        {
            modifiers = 0;
            keyCode = 0;
            if (string.IsNullOrWhiteSpace(rawHotkey)) return false;

            string token = rawHotkey.Trim();
            int i = 0;
            bool sawPrefix = false;
            while (i < token.Length)
            {
                char c = token[i];
                if (c == '%') { modifiers |= ShortcutModCommand; sawPrefix = true; i++; }
                else if (c == '#') { modifiers |= ShortcutModShift; sawPrefix = true; i++; }
                else if (c == '&') { modifiers |= ShortcutModAlt; sawPrefix = true; i++; }
                else if (c == '^') { modifiers |= ShortcutModCtrl; sawPrefix = true; i++; }
                else if (c == '_') { sawPrefix = true; i++; }
                else break;
            }
            if (!sawPrefix || i >= token.Length) return false;

            string keyPart = token.Substring(i);
            if (keyPart.Length == 1)
            {
                char ch = keyPart[0];
                if (ch >= 'a' && ch <= 'z') { keyCode = (ushort)(1 + (ch - 'a')); return true; }
                if (ch >= 'A' && ch <= 'Z') { keyCode = (ushort)(1 + (ch - 'A')); return true; }
                if (ch >= '0' && ch <= '9') { keyCode = (ushort)(30 + (ch - '0')); return true; }
                keyCode = ch switch
                {
                    '-' => 80,
                    '=' => 81,
                    '[' => 82,
                    ']' => 83,
                    '\\' => 84,
                    ';' => 85,
                    '\'' => 86,
                    ',' => 87,
                    '.' => 88,
                    '/' => 89,
                    '`' => 90,
                    _ => 0,
                };
                return keyCode != 0;
            }

            string upper = keyPart.ToUpperInvariant();
            if (upper.Length >= 2 && upper[0] == 'F' && int.TryParse(upper.Substring(1), out int fNum) && fNum >= 1 && fNum <= 12)
            {
                keyCode = (ushort)(40 + fNum);
                return true;
            }

            keyCode = upper switch
            {
                "LEFT" => 60,
                "RIGHT" => 61,
                "UP" => 62,
                "DOWN" => 63,
                "HOME" => 64,
                "END" => 65,
                "PGUP" or "PAGEUP" => 66,
                "PGDN" or "PAGEDOWN" => 67,
                "INS" or "INSERT" => 68,
                "DEL" or "DELETE" => 69,
                "TAB" => 70,
                "SPACE" => 71,
                "BACKSPACE" => 72,
                "ENTER" or "RETURN" => 73,
                "ESC" or "ESCAPE" => 74,
                _ => 0,
            };
            return keyCode != 0;
        }
    }
}
