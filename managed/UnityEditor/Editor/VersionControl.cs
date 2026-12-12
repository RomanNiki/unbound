using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor.VersionControl
{
    static class VersionControlFacts
    {
        /// <summary>Why the members that do nothing or answer a constant are as the Editor's.</summary>
        internal const string NoProvider = "No provider: nothing to release, lock, cache or wait for, as the Editor without one (tests/projects/vcsqueries)";
    }

    // UnityEditor.VersionControl in a project without a version control provider, as the Unity
    // 6000.0.71f1 Editor answers (tests/projects/vcsqueries): the provider is disabled, inactive and
    // offline with no plug-in; checking out or getting the latest fails with an error naming the
    // files (logged), a status fails without a word; assets are answered from their paths. Unbound
    // has no version control integration: a project whose settings choose a provider is said.

    /// <summary>A file or folder as version control sees it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public partial class Asset
    {
        readonly string m_Path;
        readonly States m_State;

        public Asset(string clientPath) : this(clientPath, null) { }

        /// <summary>An asset of <paramref name="clientPath"/>: a folder's path ends in '/'; its state
        /// is <paramref name="state"/> (a new asset's: none, a .meta's MetaFile, vcsqueries new.*).</summary>
        internal Asset(string clientPath, States? state)
        {
            var path = (clientPath ?? "").Replace('\\', '/');
            if (path.Length > 0 && !path.EndsWith("/", StringComparison.Ordinal) && Directory.Exists(AssetDatabase.FileOf(path))) path += "/";
            m_Path = path;
            m_State = state ?? (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ? States.MetaFile : States.None);
        }

        internal static bool IsState(States isThisState, States partOfThisState) => (isThisState & partOfThisState) != 0;

        public bool IsState(States state) => IsState(this.state, state);

        public bool IsOneOfStates(States[] states)
        {
            foreach (var s in states)
                if ((state & s) != 0) return true;
            return false;
        }

        internal bool IsUnderVersionControl => IsState(States.Synced) || IsState(States.OutOfSync) || IsState(States.AddedLocal);

        public void Edit()
        {
            var loaded = Load();
            if (loaded != null) AssetDatabase.OpenAsset(loaded);
        }

        public Object Load() => state == States.DeletedLocal || isMeta ? null : AssetDatabase.LoadAssetAtPath(path, typeof(Object));

        /// <summary>The state's main word, as the Editor's lists show it.</summary>
        internal static string StateToString(States state)
        {
            if (IsState(state, States.AddedLocal)) return "Added Local";
            if (IsState(state, States.AddedRemote)) return "Added Remote";
            if (IsState(state, States.DeletedRemote)) return "Deleted Remote";
            if (IsState(state, States.CheckedOutLocal) && !IsState(state, States.LockedLocal)) return "Checked Out Local";
            if (IsState(state, States.CheckedOutRemote) && !IsState(state, States.LockedRemote)) return "Checked Out Remote";
            if (IsState(state, States.Conflicted)) return "Conflicted";
            if (IsState(state, States.DeletedLocal)) return "Deleted Local";
            if (IsState(state, States.Local) && !(IsState(state, States.OutOfSync) || IsState(state, States.Synced))) return "Local";
            if (IsState(state, States.LockedLocal)) return "Locked Local";
            if (IsState(state, States.LockedRemote)) return "Locked Remote";
            if (IsState(state, States.OutOfSync)) return "Out Of Sync";
            if (IsState(state, States.Updating)) return "Updating Status";
            return "";
        }

        static readonly (States State, string Name)[] s_StateNames =
        {
            (States.AddedLocal, "Added Local"), (States.AddedRemote, "Added Remote"), (States.CheckedOutLocal, "Checked Out Local"),
            (States.CheckedOutRemote, "Checked Out Remote"), (States.Conflicted, "Conflicted"), (States.DeletedLocal, "Deleted Local"),
            (States.DeletedRemote, "Deleted Remote"), (States.Local, "Local"), (States.LockedLocal, "Locked Local"),
            (States.LockedRemote, "Locked Remote"), (States.OutOfSync, "Out Of Sync"), (States.Synced, "Synced"), (States.Missing, "Missing"),
            (States.ReadOnly, "ReadOnly"), (States.Unversioned, "Unversioned"), (States.Exclusive, "Exclusive"),
        };

        /// <summary>Every state's word, comma separated.</summary>
        internal static string AllStateToString(States state)
        {
            var text = new StringBuilder();
            foreach (var (s, name) in s_StateNames)
                if (IsState(state, s)) text.Append(text.Length > 0 ? ", " : "").Append(name);
            return text.ToString();
        }

        internal string StateToString() => StateToString(state);

        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public void Dispose() { }

        /// <summary>Whether this asset is in the folder <paramref name="other"/> (or below it).</summary>
        public bool IsChildOf(Asset other) =>
            other != null && other.isFolder && path.Length > other.path.Length && path.StartsWith(other.path, StringComparison.OrdinalIgnoreCase);

        public string prettyPath => path;

        public States state => m_State;

        public string path => m_Path;

        public string metaPath => isMeta ? path : (isFolder ? path.TrimEnd('/') : path) + ".meta";

        /// <summary>The asset's own path: a .meta's asset's (vcsqueries get.meta).</summary>
        public string assetPath => isMeta ? path.Substring(0, path.Length - ".meta".Length) : path;

        public bool isFolder => m_Path.EndsWith("/", StringComparison.Ordinal);

        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public bool readOnly => false;

        public bool isMeta => m_Path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public bool locked => false;

        /// <summary>The file name without its extension; a folder's is empty (vcsqueries new.data).</summary>
        public string name => isFolder ? "" : Path.GetFileNameWithoutExtension(m_Path);

        public string fullName => isFolder ? "" : Path.GetFileName(m_Path);

        /// <summary>Whether the path is a file of the project (a folder, a missing file and an empty
        /// path are not: vcsqueries new.*).</summary>
        public bool isInCurrentProject => m_Path.Length > 0 && !isFolder && File.Exists(AssetDatabase.FileOf(m_Path));

        [Flags]
        public enum States
        {
            None = 0,
            Local = 1,
            Synced = 2,
            OutOfSync = 4,
            Missing = 8,
            CheckedOutLocal = 16,
            CheckedOutRemote = 32,
            DeletedLocal = 64,
            DeletedRemote = 128,
            AddedLocal = 256,
            AddedRemote = 512,
            Conflicted = 1024,
            LockedLocal = 2048,
            LockedRemote = 4096,
            Updating = 8192,
            ReadOnly = 16384,
            MetaFile = 32768,
            MovedLocal = 65536,
            MovedRemote = 131072,
            Unversioned = 262144,
            Exclusive = 524288,
        }
    }

    [Flags]
    public enum CheckoutMode
    {
        Asset = 1,
        Meta = 2,
        Both = 3,
        Exact = 4,
    }

    [Flags]
    public enum OnlineState
    {
        Updating = 0,
        Online = 1,
        Offline = 2,
    }

    public enum CompletionAction
    {
        UpdatePendingWindow = 1,
        OnChangeContentsPendingWindow = 2,
        OnIncomingPendingWindow = 3,
        OnChangeSetsPendingWindow = 4,
        OnGotLatestPendingWindow = 5,
        OnSubmittedChangeWindow = 6,
        OnAddedChangeWindow = 7,
        OnCheckoutCompleted = 8,
    }

    [Flags]
    [Obsolete("MergeMethod is no longer used.")]
    public enum MergeMethod
    {
        MergeNone = 0,
        MergeAll = 1,
        [Obsolete("This member is no longer supported (UnityUpgradable) -> MergeNone", true)]
        MergeNonConflicting = 2,
    }

    [Flags]
    public enum ResolveMethod
    {
        UseMine = 1,
        UseTheirs = 2,
        UseMerged = 3,
    }

    [Flags]
    public enum RevertMode
    {
        Normal = 0,
        Unchanged = 1,
        KeepModifications = 2,
    }

    // Declared here for Provider.GetActiveConfigFields; the rest of its members are generated.
    [StructLayout(LayoutKind.Sequential)]
    public partial class ConfigField
    {
        internal ConfigField() { }
    }

    // Declared here for the members above; the rest of them are generated.
    [StructLayout(LayoutKind.Sequential)]
    public partial class Plugin
    {
        internal Plugin() { }
    }

    /// <summary>A change set: a new one has an empty description and the default id -1, as the
    /// Unity 6000.0.71f1 Editor answers (tests/projects/defaultstate,
    /// tests/projects/editormenusevents vcs.changeset.ctors).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public partial class ChangeSet
    {
        public static string defaultID = "-1";

        string m_Description = "", m_Id = defaultID;

        public ChangeSet() { }

        public ChangeSet(string description)
        {
            if (!Compat.EditorMenusEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.VersionControl.ChangeSet.ctor");
                return;
            }
            m_Description = description ?? "";
            m_Id = defaultID;
        }

        public ChangeSet(string description, string revision)
        {
            if (!Compat.EditorMenusEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.VersionControl.ChangeSet.ctor");
                return;
            }
            m_Description = description ?? "";
            m_Id = revision ?? defaultID;
        }

        public ChangeSet(ChangeSet other)
        {
            if (!Compat.EditorMenusEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.VersionControl.ChangeSet.ctor");
                return;
            }
            if (other != null)
            {
                m_Description = other.m_Description;
                m_Id = other.m_Id;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public void Dispose()
        {
            if (!Compat.EditorMenusEventsMeasured)
                Stubs.NotImplemented("UnityEditor.VersionControl.ChangeSet.Dispose");
        }

        public string description => m_Description;

        public string id => m_Id;
    }

    public partial class ChangeSets : List<ChangeSet>
    {
        public ChangeSets()
        {
            if (!Compat.EditorMenusEventsMeasured)
                Stubs.NotImplemented("UnityEditor.VersionControl.ChangeSets.ctor");
        }
    }

    public partial class AssetList : List<Asset>
    {
        public AssetList() { }

        /// <summary>A new list; like the Editor's, it does not copy <paramref name="src"/>.</summary>
        public AssetList(AssetList src) { }

        public AssetList Filter(bool includeFolder, params Asset.States[] states)
        {
            var filter = new AssetList();
            if (!includeFolder && (states == null || states.Length == 0)) return filter;
            foreach (var asset in this)
            {
                if (asset.isFolder)
                {
                    if (includeFolder) filter.Add(asset);
                }
                else if (asset.IsOneOfStates(states)) filter.Add(asset);
            }
            return filter;
        }

        public int FilterCount(bool includeFolder, params Asset.States[] states)
        {
            if (!includeFolder && states == null) return Count;
            int count = 0;
            foreach (var asset in this)
                if (asset.isFolder || asset.IsOneOfStates(states)) count++;
            return count;
        }

        /// <summary>The list without the assets in a folder it holds (vcsqueries assetlist.filter).</summary>
        public AssetList FilterChildren()
        {
            var unique = new AssetList();
            unique.AddRange(this);
            foreach (var asset in this) unique.RemoveAll(a => a.IsChildOf(asset));
            return unique;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public partial class Message
    {
        readonly Severity m_Severity;
        readonly string m_Message;

        internal Message() : this(Severity.Info, "") { }

        internal Message(Severity severity, string message)
        {
            m_Severity = severity;
            m_Message = message ?? "";
        }

        /// <summary>Logs the message as Unity's published C# does: "Version control:", a new line and
        /// the message, as information whatever its severity.</summary>
        public void Show() => Debug.Log("Version control:\n" + m_Message);

        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public void Dispose() { }

        public Severity severity => m_Severity;

        public string message => m_Message;

        public enum Severity
        {
            Data = 0,
            Verbose = 1,
            Info = 2,
            Warning = 3,
            Error = 4,
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public partial class Task
    {
        readonly bool m_Success;
        readonly int m_ResultCode;
        readonly Message[] m_Messages;
        readonly AssetList m_Assets = new AssetList();
        readonly ChangeSets m_ChangeSets;
        int m_UserIdentifier;

        internal Task() : this(false, 2) { }

        /// <summary>A task that has run: done, with <paramref name="messages"/>.</summary>
        internal Task(bool success, int resultCode, params Message[] messages)
        {
            m_Success = success;
            m_ResultCode = resultCode;
            m_Messages = messages ?? Array.Empty<Message>();
            m_ChangeSets = Compat.EditorMenusEventsMeasured ? new ChangeSets() : null;
        }

        /// <summary>Done already: the provider runs nothing (no provider).</summary>
        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public void Wait() { }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public void SetCompletionAction(CompletionAction action)
        {
            if (!Compat.EditorMenusEventsMeasured)
                Stubs.NotImplemented("UnityEditor.VersionControl.Task.SetCompletionAction");
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public void Dispose()
        {
            if (!Compat.EditorMenusEventsMeasured)
                Stubs.NotImplemented("UnityEditor.VersionControl.Task.Dispose");
        }

        public bool success => m_Success;

        public int resultCode => m_ResultCode;

        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public string text => "";

        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public string description => "";

        public Message[] messages => m_Messages;

        public AssetList assetList => m_Assets;

        public ChangeSets changeSets
        {
            [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
            get
            {
                if (!Compat.EditorMenusEventsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.VersionControl.Task.changeSets");
                    return default;
                }
                return m_ChangeSets;
            }
        }

        public int userIdentifier
        {
            [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
            get
            {
                if (!Compat.EditorMenusEventsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.VersionControl.Task.userIdentifier");
                    return default;
                }
                return m_UserIdentifier;
            }
            [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
            set
            {
                if (!Compat.EditorMenusEventsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.VersionControl.Task.userIdentifier");
                    return;
                }
                m_UserIdentifier = value;
            }
        }

        public int secondsSpent
        {
            [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
            get
            {
                if (!Compat.EditorMenusEventsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.VersionControl.Task.secondsSpent");
                    return default;
                }
                return -1;
            }
        }

        public int progressPct
        {
            [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
            get
            {
                if (!Compat.EditorMenusEventsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.VersionControl.Task.progressPct");
                    return default;
                }
                return -1;
            }
        }

        public string progressMessage
        {
            [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
            get
            {
                if (!Compat.EditorMenusEventsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.VersionControl.Task.progressMessage");
                    return default;
                }
                return "";
            }
        }
    }

    public partial class Provider
    {
        public delegate bool PreCheckoutCallback(AssetList list, ref string changesetID, ref string changesetDescription);
        public delegate bool PreSubmitCallback(AssetList list, ref string changesetID, ref string changesetDescription);

        /// <summary>Kept, not run (<see cref="Checkout(AssetList, CheckoutMode)"/>).</summary>
        public static PreCheckoutCallback preCheckoutCallback;
        public static PreSubmitCallback preSubmitCallback;

        /// <summary>The result code of a task the provider refuses (vcsqueries checkout.*, status.*).</summary>
        const int FailedResult = 2;
        const int SuccessResult = 1;

        static bool Measured(string member)
        {
            if (Compat.EditorMenusEventsMeasured) return true;
            Stubs.NotImplemented("UnityEditor.VersionControl.Provider." + member);
            return false;
        }

        public static bool enabled => NoProvider();

        public static bool isActive => NoProvider();

        public static bool requiresNetwork => NoProvider();

        public static bool hasChangelistSupport
        {
            [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
            get => Measured(nameof(hasChangelistSupport)) && NoProvider();
        }

        public static bool hasCheckoutSupport => NoProvider();

        public static bool hasLockingSupport => NoProvider();

        public static bool isVersioningFolders => NoProvider();

        public static OnlineState onlineState
        {
            get
            {
                NoProvider();
                return OnlineState.Offline;
            }
        }

        public static string offlineReason
        {
            get
            {
                NoProvider();
                return "";
            }
        }

        public static Task activeTask
        {
            get
            {
                NoProvider();
                return null;
            }
        }

        public static Plugin GetActivePlugin()
        {
            NoProvider();
            return null;
        }

        /// <summary>False: there is no provider. A project whose settings choose one is not supported
        /// (as AssetDatabase's editability queries, AssetEditability).</summary>
        static bool NoProvider()
        {
            if (VersionControlSettings.ChoosesProvider)
                throw new NotSupportedException("UnityEditor.VersionControl.Provider with an active version control provider ('" + VersionControlSettings.mode + "') is not supported.");
            return false;
        }

        /// <summary>The asset of a path that exists, its status being read (Updating, vcsqueries
        /// get.*); null for none.</summary>
        public static Asset GetAssetByPath(string unityPath)
        {
            if (string.IsNullOrEmpty(unityPath)) return null;
            var file = AssetDatabase.FileOf(unityPath.Replace('\\', '/'));
            return File.Exists(file) || Directory.Exists(file) ? new Asset(unityPath, Asset.States.Updating) : null;
        }

        public static Asset GetAssetByGUID(string guid)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            return string.IsNullOrEmpty(path) ? null : GetAssetByPath(path);
        }

        public static bool IsOpenForEdit(Asset asset)
        {
            NoProvider();
            return true;
        }

        [Unbound.EditorFaithful(VersionControlFacts.NoProvider)]
        public static void ClearCache() { }

        // ------------------------------------------------------------------ checkout

        public static Task Checkout(AssetList assets, CheckoutMode mode)
        {
            // Unity's C# runs a pre-checkout callback before the checkout (with the list
            // consolidated, as an exact checkout): not done here, said (not measured).
            if (preCheckoutCallback != null)
                Stubs.Ignored("UnityEditor.VersionControl.Provider.preCheckoutCallback", "is not run by a checkout yet (Unbound has no provider): the checkout is refused as offline without it");
            return Refused("check out", Paths(assets, mode));
        }

        public static Task Checkout(AssetList assets, CheckoutMode mode, ChangeSet changeset) => Checkout(assets, mode);

        public static Task Checkout(string[] assets, CheckoutMode mode) => Checkout(ListOf(assets), mode);

        public static Task Checkout(string[] assets, CheckoutMode mode, ChangeSet changeset) => Checkout(assets, mode);

        public static Task Checkout(Object[] assets, CheckoutMode mode)
        {
            var list = new AssetList();
            if (assets != null)
                foreach (var o in assets)
                    if (o != null && AssetDatabase.GetAssetPath(o) is { Length: > 0 } path) list.Add(new Asset(path));
            return Checkout(list, mode);
        }

        public static Task Checkout(Object[] assets, CheckoutMode mode, ChangeSet changeset) => Checkout(assets, mode);

        public static Task Checkout(Asset asset, CheckoutMode mode) => Checkout(ListOf(asset), mode);

        public static Task Checkout(Asset asset, CheckoutMode mode, ChangeSet changeset) => Checkout(asset, mode);

        public static Task Checkout(string asset, CheckoutMode mode) => Checkout(new[] { asset }, mode);

        public static Task Checkout(string asset, CheckoutMode mode, ChangeSet changeset) => Checkout(asset, mode);

        public static Task Checkout(Object asset, CheckoutMode mode) => Checkout(new[] { asset }, mode);

        public static Task Checkout(Object asset, CheckoutMode mode, ChangeSet changeset) => Checkout(asset, mode);

        public static bool CheckoutIsValid(AssetList assets) => NoProvider();

        public static bool CheckoutIsValid(AssetList assets, CheckoutMode mode) => NoProvider();

        public static bool CheckoutIsValid(Asset asset) => NoProvider();

        public static bool CheckoutIsValid(Asset asset, CheckoutMode mode) => NoProvider();

        // ------------------------------------------------------------------ status, get latest

        public static Task Status(AssetList assets) => Silent();

        public static Task Status(Asset asset) => Silent();

        public static Task Status(AssetList assets, bool recursively) => Silent();

        public static Task Status(Asset asset, bool recursively) => Silent();

        public static Task Status(string[] assets) => Silent();

        public static Task Status(string[] assets, bool recursively) => Silent();

        public static Task Status(string asset) => Silent();

        public static Task Status(string asset, bool recursively) => Silent();

        public static bool GetLatestIsValid(AssetList assets) => NoProvider();

        public static bool GetLatestIsValid(Asset asset) => NoProvider();

        public static Task GetLatest(AssetList assets) => Refused("get latest", Paths(assets, CheckoutMode.Asset));

        public static Task GetLatest(Asset asset) => GetLatest(ListOf(asset));

        // ------------------------------------------------------------------ remaining offline/no-provider operations

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static ConfigField[] GetActiveConfigFields()
        {
            if (!Measured(nameof(GetActiveConfigFields))) return Array.Empty<ConfigField>();
            NoProvider();
            return Array.Empty<ConfigField>();
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static AssetList GetAssetListFromSelection()
        {
            if (!Measured(nameof(GetAssetListFromSelection))) return default;
            NoProvider();
            var list = new AssetList();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var obj in Selection.objects)
            {
                if (obj == null) continue;
                var path = AssetDatabase.GetAssetPath(obj);
                if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                var asset = GetAssetByPath(path);
                if (asset != null) list.Add(asset);
            }
            return list;
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool AddIsValid(AssetList assets) => Measured(nameof(AddIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Add(AssetList assets, bool recursive) =>
            Measured(nameof(Add)) ? RefusedText("Cannot add files in offline mode", Paths(assets, CheckoutMode.Asset)) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Add(Asset asset, bool recursive) => Add(ListOf(asset), recursive);

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Delete(string assetProjectPath) => Delete(ListOf(new[] { assetProjectPath }));

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Delete(AssetList assets) =>
            Measured(nameof(Delete))
                ? RefusedText("Cannot delete files in offline mode. Please connect to the server or enable \"Work Offline\".", Paths(assets, CheckoutMode.Asset))
                : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Delete(Asset asset) => Delete(ListOf(asset));

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Move(string from, string to) =>
            Measured(nameof(Move))
                ? RefusedText("Cannot rename/move files in offline mode", string.IsNullOrEmpty(from) ? new List<string>() : new List<string> { from.Replace('\\', '/') })
                : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool LockIsValid(AssetList assets) => Measured(nameof(LockIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool LockIsValid(Asset asset) => Measured(nameof(LockIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool UnlockIsValid(AssetList assets) => Measured(nameof(UnlockIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool UnlockIsValid(Asset asset) => Measured(nameof(UnlockIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Lock(AssetList assets, bool locked)
        {
            if (!Measured(nameof(Lock))) return default;
            NoProvider();
            throw new UnityException("Current VCS plugin does not support locking.");
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Lock(Asset asset, bool locked) => Lock(ListOf(asset), locked);

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool RevertIsValid(AssetList assets, RevertMode mode) => Measured(nameof(RevertIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool RevertIsValid(Asset asset, RevertMode mode) => Measured(nameof(RevertIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Revert(AssetList assets, RevertMode mode) =>
            Measured(nameof(Revert)) ? RefusedText("Cannot revert files in offline mode", Paths(assets, CheckoutMode.Asset)) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Revert(Asset asset, RevertMode mode) => Revert(ListOf(asset), mode);

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool SubmitIsValid(ChangeSet changeset, AssetList assets) => Measured(nameof(SubmitIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Submit(ChangeSet changeset, AssetList list, string description, bool saveOnly)
        {
            if (!Measured(nameof(Submit))) return default;
            NoProvider();
            if (preSubmitCallback != null)
            {
                string cid = changeset != null ? changeset.id : ChangeSet.defaultID;
                string cdesc = description ?? "";
                bool proceed;
                try
                {
                    proceed = preSubmitCallback(list, ref cid, ref cdesc);
                }
                catch (Exception ex)
                {
                    return Internal_ErrorTask("User-created pre-submit callback has raised an exception and this submission will be blocked. Exception Message: " + ex.Message);
                }
                if (!proceed)
                    return Internal_WarningTask("User-created pre-submit callback has blocked this changeset submission.");
            }
            return RefusedText("Cannot submit changesets in offline mode", Paths(list, CheckoutMode.Asset));
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool DiffIsValid(AssetList assets) => Measured(nameof(DiffIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task DiffHead(AssetList assets, bool includingMetaFiles) =>
            Measured(nameof(DiffHead)) ? RefusedText("Cannot diff files against head in offline mode", Paths(assets, CheckoutMode.Asset)) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool ResolveIsValid(AssetList assets) => Measured(nameof(ResolveIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Resolve(AssetList assets, ResolveMethod resolveMethod) =>
            Measured(nameof(Resolve)) ? RefusedText("Cannot diff files against head in offline mode", Paths(assets, CheckoutMode.Asset)) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Merge(AssetList assets) =>
            Measured(nameof(Merge)) ? RefusedText("Cannot diff files against head in offline mode", Paths(assets, CheckoutMode.Asset)) : default;

        [Obsolete("MergeMethod is no longer used.")]
        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Merge(AssetList assets, MergeMethod method) => Merge(assets);

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static bool DeleteChangeSetsIsValid(ChangeSets changesets) => Measured(nameof(DeleteChangeSetsIsValid)) && NoProvider();

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task DeleteChangeSets(ChangeSets changesets) =>
            Measured(nameof(DeleteChangeSets)) ? RefusedText("Cannot delete changesets in offline mode", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSets() => Measured(nameof(ChangeSets)) ? RefusedText("ChangeSets", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSetDescription(ChangeSet changeset) =>
            Measured(nameof(ChangeSetDescription)) ? RefusedText("ChangeSetDescription", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSetStatus(ChangeSet changeset) =>
            Measured(nameof(ChangeSetStatus)) ? RefusedText("ChangeSetStatus", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSetStatus(string changesetID) =>
            Measured(nameof(ChangeSetStatus)) ? RefusedText("ChangeSetStatus", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSetMove(AssetList assets, ChangeSet changeset) =>
            Measured(nameof(ChangeSetMove)) ? RefusedText("Cannot move changeset files in offline mode", Paths(assets, CheckoutMode.Asset)) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSetMove(Asset asset, ChangeSet changeset) => ChangeSetMove(ListOf(asset), changeset);

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSetMove(AssetList assets, string changesetID) =>
            Measured(nameof(ChangeSetMove)) ? RefusedText("Cannot move changeset files in offline mode", Paths(assets, CheckoutMode.Asset)) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task ChangeSetMove(Asset asset, string changesetID) => ChangeSetMove(ListOf(asset), changesetID);

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Incoming() => Measured(nameof(Incoming)) ? RefusedText("Incoming", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task IncomingChangeSetAssets(ChangeSet changeset) =>
            Measured(nameof(IncomingChangeSetAssets)) ? RefusedText("IncomingChangeSetAssets", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task IncomingChangeSetAssets(string changesetID) =>
            Measured(nameof(IncomingChangeSetAssets)) ? RefusedText("IncomingChangeSetAssets", null) : default;

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task UpdateSettings()
        {
            if (!Measured(nameof(UpdateSettings))) return default;
            NoProvider();
            return new Task(true, SuccessResult);
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Internal_WarningTask(string message)
        {
            if (!Measured(nameof(Internal_WarningTask))) return default;
            var msg = new Message(Message.Severity.Warning, message);
            Debug.LogWarning("Version Control: " + msg.message);
            return new Task(true, SuccessResult, msg);
        }

        [Unbound.ImplementedIn(Compat.EditorMenusEventsFamily)]
        public static Task Internal_ErrorTask(string message)
        {
            if (!Measured(nameof(Internal_ErrorTask))) return default;
            var msg = new Message(Message.Severity.Error, message);
            Debug.LogError("Version Control: " + msg.message);
            return new Task(false, FailedResult, msg);
        }

        static Task Silent()
        {
            NoProvider();
            return new Task(false, FailedResult);
        }

        /// <summary>A refused task's error, logged: "Cannot &lt;verb&gt; files in offline mode" and the
        /// paths, one a line (vcsqueries checkout.*, getlatest).</summary>
        static Task Refused(string verb, List<string> paths) =>
            RefusedText("Cannot " + verb + " files in offline mode", paths);

        static Task RefusedText(string header, List<string> paths)
        {
            NoProvider();
            var message = new Message(Message.Severity.Error, header + (paths != null && paths.Count > 0 ? "\n" + string.Join("\n", paths) : ""));
            // The Editor logs the refusal as it makes the task (vcsqueries checkout.*.logs, editormenusevents vcs.task.*).
            Debug.LogError("Version Control: " + message.message);
            return new Task(false, FailedResult, message);
        }

        /// <summary>The paths of the assets a task names: an asset's own path, and (CheckoutMode.Meta
        /// alone) its .meta's (the measured tasks name assets: vcsqueries checkout.*).</summary>
        static List<string> Paths(AssetList assets, CheckoutMode mode)
        {
            var paths = new List<string>();
            if (assets == null) return paths;
            foreach (var asset in assets)
                if (asset != null && asset.path.Length > 0) paths.Add(mode == CheckoutMode.Meta ? asset.metaPath : asset.assetPath);
            return paths;
        }

        static AssetList ListOf(Asset asset)
        {
            var list = new AssetList();
            if (asset != null) list.Add(asset);
            return list;
        }

        static AssetList ListOf(string[] paths)
        {
            var list = new AssetList();
            if (paths != null)
                foreach (var path in paths)
                    if (!string.IsNullOrEmpty(path)) list.Add(new Asset(path));
            return list;
        }
    }

    public static partial class VersionControlUtils
    {
        /// <summary>Whether a project-relative path is under version control: one written in Assets,
        /// Packages or ProjectSettings, ordinally and with forward slashes (vcsqueries versioned.*:
        /// not with backslashes, another case or absolute; AssetEditability's rule).</summary>
        public static bool IsPathVersioned(string path) => !string.IsNullOrEmpty(path) && AssetDatabase.IsVersionedPath(path);
    }
}

namespace UnityEditor
{
    public sealed partial class VersionControlSettings : Object
    {
        /// <summary>A mode a script set this session when no VersionControlSettings.asset is
        /// readable or on an unmeasured Unity release family.</summary>
        static string s_SetMode;

        internal static void Reset() => s_SetMode = null;

        /// <summary>The built-in VCS modes accepted by VersionControlSettings.mode in Unity 6000.0.71f1
        /// without an external VCS package (tests/projects/scenesave settings-persistence vcs.edge.*);
        /// other values are ignored without throwing or logging.</summary>
        static bool IsAcceptedMode(string value) => value is "Visible Meta Files" or "Hidden Meta Files" or "Perforce";

        /// <summary>The project's version control mode (ProjectSettings/VersionControlSettings.asset
        /// m_Mode as the settings hold it; "Visible Meta Files" without it, vcsqueries settings.mode).
        /// Setting an accepted mode writes ProjectSettings/VersionControlSettings.asset on SaveAssets
        /// and Editor exit (also after leaving Play mode; matches Unity 6000.0.71f1,
        /// tests/projects/scenesave settings-persistence and settings-persistence-play).</summary>
        public static string mode
        {
            get => s_SetMode ?? (SettingsAssets.ReadBody("VersionControlSettings")?.Get("m_Mode")?.Text is { Length: > 0 } mode ? mode : "Visible Meta Files");
            set
            {
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.VersionControlSettings.mode setter", "keeps the mode for the session on unmeasured Unity release families");
                    s_SetMode = value ?? "";
                    return;
                }
                if (!IsAcceptedMode(value)) return;
                if (SettingsAssets.ReadBody("VersionControlSettings") == null)
                {
                    Stubs.Ignored("UnityEditor.VersionControlSettings.mode", "the project has no readable VersionControlSettings.asset");
                    s_SetMode = value;
                    return;
                }
                s_SetMode = null;
                SettingsAssets.Edit("VersionControlSettings",
                    body => body.Set("m_Mode", YText.Scalar(UnityYamlWriter.Scalar(value))),
                    keptFromPlayMode: true);
            }
        }

        /// <summary>Whether the mode chooses a version control provider (not one of the modes without
        /// one), which Unbound does not support.</summary>
        internal static bool ChoosesProvider => mode is not ("" or "Visible Meta Files" or "Hidden Meta Files" or "Generic");
    }
}
