using System;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Events;

namespace UnityEditor
{
    public sealed partial class EditorGUIUtility : GUIUtility
    {
        [Serializable]
        internal partial class EditorLockTrackerWithActiveEditorTracker : EditorLockTracker
        {
            [SerializeField, HideInInspector]
            ActiveEditorTracker m_Tracker;

            public EditorLockTrackerWithActiveEditorTracker() { }

            internal override bool isLocked
            {
                [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
                get
                {
                    if (!Compat.EditorGuiHelpersMeasured)
                    {
                        Stubs.NotImplemented("UnityEditor.EditorGUIUtility.EditorLockTrackerWithActiveEditorTracker.isLocked");
                        return default;
                    }
                    if (m_Tracker != null)
                    {
                        base.isLocked = m_Tracker.isLocked;
                        return m_Tracker.isLocked;
                    }
                    return base.isLocked;
                }
                [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
                set
                {
                    if (!Compat.EditorGuiHelpersMeasured)
                    {
                        Stubs.NotImplemented("UnityEditor.EditorGUIUtility.EditorLockTrackerWithActiveEditorTracker.isLocked");
                        return;
                    }
                    if (m_Tracker != null)
                        m_Tracker.isLocked = value;
                    base.isLocked = value;
                }
            }

            internal ActiveEditorTracker tracker
            {
                [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
                get
                {
                    if (!Compat.EditorGuiHelpersMeasured)
                    {
                        Stubs.NotImplemented("UnityEditor.EditorGUIUtility.EditorLockTrackerWithActiveEditorTracker.tracker");
                        return default;
                    }
                    return m_Tracker;
                }
                [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
                set
                {
                    if (!Compat.EditorGuiHelpersMeasured)
                    {
                        Stubs.NotImplemented("UnityEditor.EditorGUIUtility.EditorLockTrackerWithActiveEditorTracker.tracker");
                        return;
                    }
                    m_Tracker = value;
                    if (m_Tracker != null)
                        isLocked = m_Tracker.isLocked;
                }
            }
        }

        [Serializable]
        internal partial class EditorLockTracker
        {
            [Serializable]
            public partial class LockStateEvent : UnityEvent<bool>
            {
                public LockStateEvent() { }
            }

            [HideInInspector]
            internal LockStateEvent lockStateChanged = new LockStateEvent();

            const string k_LockMenuText = "Lock";
            static GUIContent s_LockMenuGUIContent;
            static GUIContent LockMenuGUIContent => s_LockMenuGUIContent ??= TrTextContent(k_LockMenuText);

            [SerializeField, HideInInspector]
            bool m_IsLocked;

            public EditorLockTracker() { }

            internal virtual bool isLocked
            {
                [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
                get
                {
                    if (!Compat.EditorGuiHelpersMeasured)
                    {
                        Stubs.NotImplemented("UnityEditor.EditorGUIUtility.EditorLockTracker.isLocked");
                        return default;
                    }
                    return m_IsLocked;
                }
                [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
                set
                {
                    if (!Compat.EditorGuiHelpersMeasured)
                    {
                        Stubs.NotImplemented("UnityEditor.EditorGUIUtility.EditorLockTracker.isLocked");
                        return;
                    }
                    bool wasLocked = m_IsLocked;
                    m_IsLocked = value;
                    if (wasLocked != m_IsLocked)
                        lockStateChanged.Invoke(m_IsLocked);
                }
            }

            [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
            internal virtual void AddItemsToMenu(GenericMenu menu, bool disabled = false)
            {
                if (!Compat.EditorGuiHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.EditorLockTracker.AddItemsToMenu");
                    return;
                }
                if (disabled)
                    menu.AddDisabledItem(LockMenuGUIContent);
                else
                    menu.AddItem(LockMenuGUIContent, isLocked, FlipLocked);
            }

            void FlipLocked() => isLocked = !isLocked;
        }
    }
}
