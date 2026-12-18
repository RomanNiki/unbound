using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityEditor.IMGUI.Controls
{
    public unsafe partial class AdvancedDropdownItem : IComparable
    {
        readonly List<AdvancedDropdownItem> m_Children = new List<AdvancedDropdownItem>();
        string m_Name;
        string m_Tooltip = "";
        string m_DisplayName;
        Texture2D m_Icon;
        int m_Id;
        int m_ElementIndex = -1;
        bool m_Enabled = true;
        bool m_IsSeparator;
        object m_UserData;
        GUIContent m_Content;

        public AdvancedDropdownItem(string name)
        {
            m_Name = name ?? "";
            m_Id = m_Name.GetHashCode();
        }

        public string name
        {
            get => m_Name;
            set
            {
                m_Name = value ?? "";
                m_Content = null;
            }
        }

        internal GUIContent content => m_Content ??= new GUIContent(displayName, m_Icon, m_Tooltip);

        internal string tooltip
        {
            get => m_Tooltip;
            set
            {
                m_Tooltip = value ?? "";
                m_Content = null;
            }
        }

        internal virtual string displayName
        {
            get => m_DisplayName ?? m_Name;
            set
            {
                m_DisplayName = value;
                m_Content = null;
            }
        }

        public Texture2D icon
        {
            get => m_Icon;
            set
            {
                m_Icon = value;
                m_Content = null;
            }
        }

        public int id
        {
            get => m_Id;
            set => m_Id = value;
        }

        internal int elementIndex
        {
            get => m_ElementIndex;
            set => m_ElementIndex = value;
        }

        public bool enabled
        {
            get => m_Enabled;
            set => m_Enabled = value;
        }

        internal object userData
        {
            get => m_UserData;
            set => m_UserData = value;
        }

        public IEnumerable<AdvancedDropdownItem> children => m_Children;

        internal bool hasChildren => m_Children.Count > 0;

        public void AddChild(AdvancedDropdownItem child)
        {
            if (child != null && !ReferenceEquals(child, this)) m_Children.Add(child);
        }

        public void AddSeparator()
        {
            m_Children.Add(new AdvancedDropdownItem("") { m_IsSeparator = true, m_Enabled = false });
        }

        internal bool IsSeparator() => m_IsSeparator;

        internal void SortChildren(Comparison<AdvancedDropdownItem> comparer, bool recursive = false)
        {
            if (comparer == null) return;
            SortChildrenInternal(comparer, recursive, recursive ? new HashSet<AdvancedDropdownItem>(ReferenceEqualityComparer.Instance) : null, 0);
        }

        void SortChildrenInternal(Comparison<AdvancedDropdownItem> comparer, bool recursive, HashSet<AdvancedDropdownItem> visited, int depth)
        {
            if (depth > 64) return;
            if (visited != null && !visited.Add(this)) return;
            m_Children.Sort(comparer);
            if (recursive)
            {
                for (int i = 0; i < m_Children.Count; i++)
                    m_Children[i].SortChildrenInternal(comparer, true, visited, depth + 1);
            }
        }

        public virtual int CompareTo(object o)
        {
            if (o is AdvancedDropdownItem other)
                return string.Compare(m_Name, other.m_Name, StringComparison.Ordinal);
            return 0;
        }

        public override int GetHashCode() => m_Id;

        public override string ToString() => m_Name ?? "";
    }

    [Serializable]
    public unsafe partial class AdvancedDropdownState
    {
        readonly Dictionary<int, int> m_SelectedIndices = new Dictionary<int, int>();
        readonly Dictionary<int, Vector2> m_ScrollStates = new Dictionary<int, Vector2>();

        public AdvancedDropdownState() { }

        internal int GetSelectedIndex(AdvancedDropdownItem item)
        {
            if (item == null) return -1;
            return m_SelectedIndices.TryGetValue(item.id, out int idx) ? idx : -1;
        }

        internal void SetSelectedIndex(AdvancedDropdownItem item, int index)
        {
            if (item == null) return;
            m_SelectedIndices[item.id] = index;
        }

        internal void SetSelectionOnItem(AdvancedDropdownItem item, int selectedIndex) =>
            SetSelectedIndex(item, selectedIndex);

        internal AdvancedDropdownItem GetSelectedChild(AdvancedDropdownItem item)
        {
            if (item == null) return null;
            int idx = GetSelectedIndex(item);
            if (idx < 0) return null;
            int i = 0;
            foreach (var c in item.children)
            {
                if (i == idx) return c;
                i++;
            }
            return null;
        }

        internal void MoveDownSelection(AdvancedDropdownItem item)
        {
            if (item == null) return;
            int count = 0;
            foreach (var _ in item.children) count++;
            if (count == 0) return;
            int next = Math.Min(count - 1, GetSelectedIndex(item) + 1);
            SetSelectedIndex(item, next);
        }

        internal void MoveUpSelection(AdvancedDropdownItem item)
        {
            if (item == null) return;
            int next = Math.Max(0, GetSelectedIndex(item) - 1);
            SetSelectedIndex(item, next);
        }

        internal Vector2 GetScrollState(AdvancedDropdownItem item)
        {
            if (item == null) return Vector2.zero;
            return m_ScrollStates.TryGetValue(item.id, out var v) ? v : Vector2.zero;
        }

        internal void SetScrollState(AdvancedDropdownItem item, Vector2 scrollState)
        {
            if (item == null) return;
            m_ScrollStates[item.id] = scrollState;
        }
    }

    internal unsafe partial class AdvancedDropdownWindow : EditorWindow
    {
        bool m_ShowHeader = true;
        bool m_Searchable = true;
        bool m_CloseOnSelection = true;
        string m_SearchString = "";

        public AdvancedDropdownWindow() { }

        internal bool showHeader
        {
            get => m_ShowHeader;
            set => m_ShowHeader = value;
        }

        internal bool searchable
        {
            get => m_Searchable;
            set => m_Searchable = value;
        }

        internal bool closeOnSelection
        {
            get => m_CloseOnSelection;
            set => m_CloseOnSelection = value;
        }

        protected internal string searchString
        {
            get => m_SearchString;
            set => m_SearchString = value ?? "";
        }
    }

    public unsafe abstract partial class AdvancedDropdown
    {
        internal AdvancedDropdownWindow m_WindowInstance;
        internal AdvancedDropdownState m_State;
        Vector2 m_MinimumSize;
        Vector2 m_MaximumSize;

        public AdvancedDropdown(AdvancedDropdownState state)
        {
            m_State = state ?? new AdvancedDropdownState();
        }

        protected Vector2 minimumSize
        {
            get => m_MinimumSize;
            set => m_MinimumSize = value;
        }

        internal Vector2 maximumSize
        {
            get => m_MaximumSize;
            set => m_MaximumSize = value;
        }

        protected abstract AdvancedDropdownItem BuildRoot();

        [Unbound.EditorFaithful("Unity's base AdvancedDropdown.ItemSelected virtual callback is a no-op (Unity 6000.0)")]
        protected virtual void ItemSelected(AdvancedDropdownItem item) { }

        public void Show(Rect rect)
        {
            var root = BuildRoot();
            if (root == null) return;
            var menu = new GenericMenu();
            var visited = new HashSet<AdvancedDropdownItem>(ReferenceEqualityComparer.Instance) { root };
            PopulateMenu(menu, root, "", visited, 0);
            menu.DropDown(rect);
        }

        void PopulateMenu(GenericMenu menu, AdvancedDropdownItem parent, string prefix, HashSet<AdvancedDropdownItem> visited, int depth)
        {
            if (depth > 64) return;
            foreach (var child in parent.children)
            {
                if (child == null) continue;
                if (child.IsSeparator())
                {
                    menu.AddSeparator(prefix);
                    continue;
                }
                string path = string.IsNullOrEmpty(prefix) ? child.name : (prefix + "/" + child.name);
                if (child.hasChildren)
                {
                    if (visited.Add(child))
                        PopulateMenu(menu, child, path, visited, depth + 1);
                }
                else
                {
                    var captured = child;
                    if (captured.enabled)
                        menu.AddItem(new GUIContent(path), false, () => ItemSelected(captured));
                    else
                        menu.AddDisabledItem(new GUIContent(path));
                }
            }
        }
    }
}
