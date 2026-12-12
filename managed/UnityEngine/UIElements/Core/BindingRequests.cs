using System;
using System.Collections.Generic;

namespace UnityEngine.UIElements
{
    internal partial class EnumFlagsFieldValueDecoratorAttribute : PropertyAttribute
    {
        public EnumFlagsFieldValueDecoratorAttribute() { }
    }

    internal partial class ObjectPool<T> where T : new()
    {
        readonly Stack<T> m_Stack = new Stack<T>();
        int m_MaxSize;
        internal Func<T> CreateFunc;

        public int maxSize
        {
            get => m_MaxSize;
            set
            {
                m_MaxSize = Math.Max(0, value);
                while (m_Stack.Count > m_MaxSize) m_Stack.Pop();
            }
        }

        public ObjectPool(Func<T> CreateFunc, int maxSize = 100)
        {
            m_MaxSize = Math.Max(0, maxSize);
            this.CreateFunc = CreateFunc ?? (() => new T());
        }

        public int Size() => m_Stack.Count;

        public void Clear() => m_Stack.Clear();

        public T Get() => m_Stack.Count == 0 ? CreateFunc() : m_Stack.Pop();

        public void Release(T element)
        {
            if (m_Stack.Count < m_MaxSize) m_Stack.Push(element);
        }
    }

    internal partial interface IBindingRequest
    {
        void Bind(VisualElement element);
        void Release();
    }

    internal static class UaBindingRequests
    {
        static readonly PropertyName s_BindingRequestObjectVEPropertyName = new PropertyName("__unity-binding-request-object");

        public static void Add(VisualElement ve, IBindingRequest req)
        {
            var list = ve.GetProperty(s_BindingRequestObjectVEPropertyName) as List<IBindingRequest>;
            if (list == null)
            {
                list = new List<IBindingRequest>(2);
                ve.SetProperty(s_BindingRequestObjectVEPropertyName, list);
            }
            list.Add(req);
            ve.IncrementVersion(VersionChangeType.Bindings);
            ve.elementPanel?.UaRegisterPendingBindingRequests(ve);
        }

        public static void Clear(VisualElement ve)
        {
            if (!(ve.GetProperty(s_BindingRequestObjectVEPropertyName) is List<IBindingRequest> list)) return;
            for (int i = 0; i < list.Count; i++) list[i]?.Release();
            list.Clear();
            ve.SetProperty(s_BindingRequestObjectVEPropertyName, null);
            ve.elementPanel?.UaUnregisterPendingBindingRequests(ve);
        }

        public static bool HasAny(VisualElement ve) =>
            ve.GetProperty(s_BindingRequestObjectVEPropertyName) is List<IBindingRequest> list && list.Count > 0;

        public static List<IBindingRequest> Take(VisualElement ve)
        {
            if (!(ve.GetProperty(s_BindingRequestObjectVEPropertyName) is List<IBindingRequest> list)) return null;
            ve.SetProperty(s_BindingRequestObjectVEPropertyName, null);
            return list;
        }
    }
}
