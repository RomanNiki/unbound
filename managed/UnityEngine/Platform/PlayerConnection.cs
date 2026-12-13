using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine.Events;
using Unbound.Runtime;

namespace UnityEngine
{
    internal partial interface IPlayerEditorConnectionNative
    {
        void Initialize();
        void DisconnectAll();
        void SendMessage(Guid messageId, byte[] data, int playerId);
        bool TrySendMessage(Guid messageId, byte[] data, int playerId);
        void Poll();
        void RegisterInternal(Guid messageId);
        void UnregisterInternal(Guid messageId);
        bool IsConnected();
    }
}

namespace UnityEngine.Networking.PlayerConnection
{
    public partial interface IEditorPlayerConnection { }
    /// <summary>Player connection subscriptions, incoming callbacks, and disconnected sends
    /// (matches Unity 6000.0.71f1, tests/projects/editorapi and tests/projects/editormenusevents).</summary>
    [Serializable]
    public partial class PlayerConnection : ScriptableObject, IEditorPlayerConnection
    {
        internal static IPlayerEditorConnectionNative connectionNative;

        readonly ConnectionMessageRegistry m_Messages = new ConnectionMessageRegistry();
        readonly UnityEvent<int> m_Connected = new UnityEvent<int>();
        readonly UnityEvent<int> m_Disconnected = new UnityEvent<int>();
        [SerializeField] readonly List<int> m_connectedPlayers = new List<int>();
        static PlayerConnection s_Instance;
        bool m_Initialized;
        public PlayerConnection() { }
        public static PlayerConnection instance
        {
            get
            {
                if (s_Instance == null)
                {
                    s_Instance = CreateInstance<PlayerConnection>();
                    s_Instance.hideFlags = HideFlags.HideAndDontSave;
                }
                return s_Instance;
            }
        }
        public bool isConnected
        {
            get
            {
                if (Compat.EditorMenusEventsMeasured && connectionNative != null)
                    return connectionNative.IsConnected();
                MainThreadCheck.Check("IsConnected");
                return false;
            }
        }
        public void OnEnable()
        {
            if (m_Initialized) return;
            m_Initialized = true;
            if (Compat.EditorMenusEventsMeasured && connectionNative != null)
            {
                connectionNative.Initialize();
                return;
            }
            MainThreadCheck.Check("Initialize");
        }
        static void Validate(Guid messageId)
        {
            if (messageId == Guid.Empty) throw new ArgumentException("Cant be Guid.Empty", nameof(messageId));
        }
        public void Register(Guid messageId, UnityAction<MessageEventArgs> callback)
        {
            Validate(messageId);
            if (!m_Messages.Contains(messageId))
            {
                if (Compat.EditorMenusEventsMeasured && connectionNative != null)
                    connectionNative.RegisterInternal(messageId);
                else
                    MainThreadCheck.Check("RegisterInternal");
            }
            m_Messages.Register(messageId, callback, persistent: false);
        }
        public void Unregister(Guid messageId, UnityAction<MessageEventArgs> callback)
        {
            m_Messages.Unregister(messageId, callback);
            if (!m_Messages.Contains(messageId))
            {
                if (Compat.EditorMenusEventsMeasured && connectionNative != null)
                    connectionNative.UnregisterInternal(messageId);
                else
                    MainThreadCheck.Check("UnregisterInternal");
            }
        }
        public void RegisterConnection(UnityAction<int> callback)
        {
            if (Compat.EditorMenusEventsMeasured && callback != null)
                for (int i = 0; i < m_connectedPlayers.Count; i++)
                    callback(m_connectedPlayers[i]);
            m_Connected.AddListener(callback);
        }
        public void RegisterDisconnection(UnityAction<int> callback) => m_Disconnected.AddListener(callback);
        public void UnregisterConnection(UnityAction<int> callback) => m_Connected.RemoveListener(callback);
        public void UnregisterDisconnection(UnityAction<int> callback) => m_Disconnected.RemoveListener(callback);
        public void Send(Guid messageId, byte[] data)
        {
            Validate(messageId);
            if (Compat.EditorMenusEventsMeasured && connectionNative != null)
            {
                connectionNative.SendMessage(messageId, data, 0);
                return;
            }
            MainThreadCheck.Check("SendMessage");
        }
        public bool TrySend(Guid messageId, byte[] data)
        {
            Validate(messageId);
            if (Compat.EditorMenusEventsMeasured && connectionNative != null)
                return connectionNative.TrySendMessage(messageId, data, 0);
            MainThreadCheck.Check("TrySendMessage");
            return false;
        }
        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public bool BlockUntilRecvMsg(Guid messageId, int timeout)
        {
            if (!Compat.EditorMenusEventsMeasured)
            {
                Stubs.NotImplemented("UnityEngine.Networking.PlayerConnection.PlayerConnection.BlockUntilRecvMsg");
                return false;
            }
            bool msgReceived = false;
            UnityAction<MessageEventArgs> callback = _ => msgReceived = true;
            var startTime = DateTime.Now;
            Register(messageId, callback);
            try
            {
                while ((DateTime.Now - startTime).TotalMilliseconds < timeout && !msgReceived)
                {
                    if (connectionNative != null)
                    {
                        connectionNative.Poll();
                        if (!msgReceived) Thread.Sleep(1);
                    }
                    else
                    {
                        MainThreadCheck.Check("PollInternal");
                        Thread.Sleep(1);
                    }
                }
            }
            finally
            {
                Unregister(messageId, callback);
            }
            return msgReceived;
        }
        public void DisconnectAll()
        {
            if (Compat.EditorMenusEventsMeasured && connectionNative != null)
            {
                connectionNative.DisconnectAll();
                return;
            }
            MainThreadCheck.Check("DisconnectAll");
        }
        static void MessageCallbackInternal(IntPtr data, ulong size, ulong guid, string messageId)
        {
            byte[] bytes = null;
            if (size != 0)
            {
                bytes = new byte[checked((int)size)];
                Marshal.Copy(data, bytes, 0, bytes.Length);
            }
            instance.m_Messages.Invoke(new Guid(messageId), new MessageEventArgs { playerId = (int)guid, data = bytes });
        }
        static void ConnectedCallbackInternal(int playerId)
        {
            instance.m_connectedPlayers.Add(playerId);
            instance.m_Connected.Invoke(playerId);
        }
        static void DisconnectedCallback(int playerId)
        {
            instance.m_connectedPlayers.RemoveAll(p => p == playerId);
            instance.m_Disconnected.Invoke(playerId);
        }

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (connectionNative != null && (oldContext == null || GameDomain.BelongsTo(connectionNative.GetType(), oldContext)))
                connectionNative = null;
            var current = s_Instance;
            if (current == null) return;
            var native = Compat.EditorMenusEventsMeasured ? connectionNative : null;
            current.m_Messages.RemoveDomainListeners(oldContext, native != null ? native.UnregisterInternal : null);
            current.m_Connected.RemoveDomainListeners(oldContext);
            current.m_Disconnected.RemoveDomainListeners(oldContext);
        }
    }
}
