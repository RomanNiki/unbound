using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace UnityEditor.Android
{
    public unsafe abstract partial class AndroidProjectFilesModifier : global::UnityEditor.Build.IOrderedCallback
    {
        protected AndroidProjectFilesModifier() { }

        [Unbound.EditorFaithful("Unity's base AndroidProjectFilesModifier.callbackOrder returns 0")]
        public virtual int callbackOrder => 0;

        public virtual AndroidProjectFilesModifierContext Setup()
        {
            return new AndroidProjectFilesModifierContext();
        }

        public abstract void OnModifyAndroidProjectFiles(AndroidProjectFiles projectFiles);
    }

    public unsafe partial class AndroidProjectFilesModifierContext
    {
        readonly AdditionalDependencies m_Dependencies = new AdditionalDependencies();
        readonly AdditionalOutputs m_Outputs = new AdditionalOutputs();
        internal readonly Dictionary<string, object> m_UserData = new Dictionary<string, object>(StringComparer.Ordinal);
        internal readonly List<(string Source, string Destination)> m_FilesToCopy = new List<(string, string)>();

        public AndroidProjectFilesModifierContext() { }

        public AdditionalDependencies Dependencies => m_Dependencies;
        public AdditionalOutputs Outputs => m_Outputs;

        public void SetData(string key, string value)
        {
            if (key != null) m_UserData[key] = value;
        }

        public void SetData<T>(string key, T value)
        {
            if (key != null) m_UserData[key] = value;
        }

        public void AddFileToCopy(string source, string destination)
        {
            if (!string.IsNullOrEmpty(source) && !string.IsNullOrEmpty(destination))
                m_FilesToCopy.Add((source, destination));
        }

        public unsafe partial class AdditionalDependencies
        {
            string[] m_DependencyFiles = Array.Empty<string>();
            string[] m_DependencyFilesAsGUIDs = Array.Empty<string>();

            internal AdditionalDependencies() { }

            public string[] DependencyFiles
            {
                get => m_DependencyFiles;
                set => m_DependencyFiles = value ?? Array.Empty<string>();
            }

            public string[] DependencyFilesAsGUIDs
            {
                get => m_DependencyFilesAsGUIDs;
                set => m_DependencyFilesAsGUIDs = value ?? Array.Empty<string>();
            }
        }

        public unsafe partial class AdditionalOutputs
        {
            readonly List<string> m_Manifests = new List<string>();
            readonly List<string> m_BuildGradleFiles = new List<string>();
            readonly List<string> m_GradleSettings = new List<string>();
            readonly List<string> m_GradleProperties = new List<string>();
            readonly List<string> m_FilesWithContents = new List<string>();

            internal AdditionalOutputs() { }

            public void AddManifestFile(string path)
            {
                if (!string.IsNullOrEmpty(path)) m_Manifests.Add(path);
            }

            public void AddBuildGradleFile(string path)
            {
                if (!string.IsNullOrEmpty(path)) m_BuildGradleFiles.Add(path);
            }

            public void AddGradleSettingsFile(string path)
            {
                if (!string.IsNullOrEmpty(path)) m_GradleSettings.Add(path);
            }

            public void AddGradlePropertiesFile(string path)
            {
                if (!string.IsNullOrEmpty(path)) m_GradleProperties.Add(path);
            }

            public void AddFileWithContents(string path)
            {
                if (!string.IsNullOrEmpty(path)) m_FilesWithContents.Add(path);
            }

            internal List<string> AdditionalManifests => m_Manifests;
            internal List<string> AdditionalBuildGradleFiles => m_BuildGradleFiles;
            internal List<string> AdditionalGradleSettings => m_GradleSettings;
            internal List<string> AdditionalGradleProperties => m_GradleProperties;
            internal List<string> AdditionalFilesWithContents => m_FilesWithContents;
        }
    }

    public unsafe partial class AndroidProjectFiles
    {
        readonly Dictionary<string, object> m_UserData = new Dictionary<string, object>(StringComparer.Ordinal);
        readonly Dictionary<string, global::Unity.Android.Gradle.Manifest.AndroidManifestFile> m_Manifests =
            new Dictionary<string, global::Unity.Android.Gradle.Manifest.AndroidManifestFile>(StringComparer.Ordinal);
        readonly Dictionary<string, byte[]> m_FilesWithContents =
            new Dictionary<string, byte[]>(StringComparer.Ordinal);

        public AndroidProjectFiles() { }

        internal void CopyDataFrom(AndroidProjectFilesModifierContext context)
        {
            if (context == null) return;
            foreach (var kv in context.m_UserData)
                m_UserData[kv.Key] = kv.Value;
        }

        public void SetManifestFile(string path, global::Unity.Android.Gradle.Manifest.AndroidManifestFile manifest)
        {
            if (!string.IsNullOrEmpty(path) && manifest != null)
                m_Manifests[path] = manifest;
        }

        public void SetFileContents(string path, string contents)
        {
            if (!string.IsNullOrEmpty(path))
                m_FilesWithContents[path] = Encoding.UTF8.GetBytes(contents ?? string.Empty);
        }

        public void SetFileContents(string path, byte[] contents)
        {
            if (!string.IsNullOrEmpty(path))
                m_FilesWithContents[path] = contents ?? Array.Empty<byte>();
        }

        public string GetData(string key)
        {
            if (key != null && m_UserData.TryGetValue(key, out var val))
                return val as string ?? val?.ToString();
            return null;
        }

        public T GetData<T>(string key)
        {
            if (key != null && m_UserData.TryGetValue(key, out var val))
            {
                if (val is T typed) return typed;
                if (val is string json && !string.IsNullOrEmpty(json))
                    return global::UnityEngine.JsonUtility.FromJson<T>(json);
            }
            return default;
        }

        internal Dictionary<string, global::Unity.Android.Gradle.Manifest.AndroidManifestFile> AdditionalManifestsDictionary => m_Manifests;
        internal Dictionary<string, byte[]> AdditionalFilesWithContentsDictionary => m_FilesWithContents;
    }
}

namespace Unity.Android.Gradle.Manifest
{
    public unsafe abstract partial class BaseAttribute
    {
        readonly BaseElement m_Parent;
        readonly string m_Name;
        string m_Value;

        internal BaseAttribute(BaseElement parent, string name)
        {
            m_Parent = parent;
            m_Name = name ?? string.Empty;
        }

        internal BaseAttribute(BaseElement parent, BaseAttribute attribute)
        {
            m_Parent = parent;
            m_Name = attribute?.m_Name ?? string.Empty;
            m_Value = attribute?.m_Value;
        }

        private protected BaseElement Parent => m_Parent;
        public string Name => m_Name;
        internal string Value => m_Value;

        internal void SetRaw(string value) => m_Value = value;
        internal void UpdateValue(string value) => m_Value = value;
        public void Remove() => m_Value = null;
    }

    public unsafe sealed partial class AttributeString : BaseAttribute
    {
        internal AttributeString(BaseElement parent, string name) : base(parent, name) { }
        internal AttributeString(BaseElement parent, AttributeString attribute) : base(parent, attribute) { }

        public void Set(string value) => UpdateValue(value);
        public string Get() => Value;
        public bool Equals(string value) => string.Equals(Value, value, StringComparison.Ordinal);
        public bool EqualsTrue() => string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public unsafe sealed partial class AttributeBoolean : BaseAttribute
    {
        internal AttributeBoolean(BaseElement parent, string name) : base(parent, name) { }
        internal AttributeBoolean(BaseElement parent, AttributeBoolean attribute) : base(parent, attribute) { }

        public void Set(bool value) => UpdateValue(value ? "true" : "false");
        public bool? Get() => bool.TryParse(Value, out var b) ? b : (bool?)null;
    }

    public unsafe sealed partial class AttributeInteger : BaseAttribute
    {
        internal AttributeInteger(BaseElement parent, string name) : base(parent, name) { }
        internal AttributeInteger(BaseElement parent, AttributeInteger attribute) : base(parent, attribute) { }

        public void Set(int value) => UpdateValue(value.ToString(CultureInfo.InvariantCulture));
        public int? Get() => int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (int?)null;
    }

    public unsafe abstract partial class BaseAttributesContainer
    {
        private protected readonly BaseElement m_Parent;

        internal BaseAttributesContainer(BaseElement parent)
        {
            m_Parent = parent;
        }

        internal BaseAttributesContainer(BaseElement parent, BaseAttributesContainer container)
        {
            m_Parent = parent;
        }
    }

    public unsafe partial class ElementsList<T> : IEnumerable<T>, IEnumerable where T : BaseElement
    {
        readonly BaseElement m_Parent;
        readonly List<T> m_Items = new List<T>();

        internal ElementsList(BaseElement parent)
        {
            m_Parent = parent;
        }

        internal ElementsList(ElementsList<T> elementList, BaseElement parent)
        {
            m_Parent = parent;
            if (elementList != null)
            {
                foreach (var item in elementList.m_Items)
                {
                    if (item != null)
                        AddElement(item.Clone() as T ?? item);
                }
            }
        }

        internal BaseElement Parent => m_Parent;
        public int Count => m_Items.Count;

        public T this[int p0]
        {
            get => m_Items[p0];
            internal set => m_Items[p0] = value;
        }

        public void AddElement(T element)
        {
            if (element == null) return;
            element.Parent = m_Parent;
            m_Items.Add(element);
        }

        public void AddElementsRange(IEnumerable<T> elements)
        {
            if (elements == null) return;
            foreach (var e in elements) AddElement(e);
        }

        public void Clear() => m_Items.Clear();

        internal IList ToList() => m_Items;

        public IEnumerator<T> GetEnumerator() => m_Items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => m_Items.GetEnumerator();
    }

    public unsafe partial class BaseElement : ICloneable
    {
        readonly string m_ElementName;
        BaseElement m_Parent;
        readonly Dictionary<string, BaseAttribute> m_CustomAttributes = new Dictionary<string, BaseAttribute>(StringComparer.Ordinal);
        readonly Dictionary<string, BaseAttribute> m_DefaultAttributes = new Dictionary<string, BaseAttribute>(StringComparer.Ordinal);
        readonly List<IList> m_ElementLists = new List<IList>();
        readonly ElementsList<BaseElement> m_CustomElements;

        private protected BaseElement(string elementName)
        {
            m_ElementName = elementName ?? string.Empty;
            m_CustomElements = new ElementsList<BaseElement>(this);
        }

        private protected BaseElement(BaseElement element)
        {
            m_ElementName = element?.m_ElementName ?? string.Empty;
            m_CustomElements = new ElementsList<BaseElement>(this);
            CopyCustomStateFrom(element);
        }

        private protected void CopyCustomStateFrom(BaseElement element)
        {
            if (element == null) return;
            foreach (var kv in element.m_CustomAttributes)
                SetCustomAttribute(kv.Key, kv.Value.Value);
            foreach (var child in element.m_CustomElements)
                m_CustomElements.AddElement(child.Clone());
        }

        private protected void CopyDefaultAttributesFrom(BaseElement element)
        {
            if (element == null) return;
            foreach (var kv in element.m_DefaultAttributes)
            {
                if (kv.Value.Value != null && m_DefaultAttributes.TryGetValue(kv.Key, out var target))
                    target.UpdateValue(kv.Value.Value);
            }
        }

        public string GetName() => m_ElementName;
        internal BaseElement Parent { get => m_Parent; set => m_Parent = value; }
        public ElementsList<BaseElement> CustomElements => m_CustomElements;

        object ICloneable.Clone() => Clone();
        internal virtual BaseElement Clone() => new BaseElement(this);

        internal T AddDefaultAttribute<T>(T attribute) where T : BaseAttribute
        {
            if (attribute != null) m_DefaultAttributes[attribute.Name] = attribute;
            return attribute;
        }

        private protected ElementsList<T> AddElementsList<T>(ElementsList<T> elementsList) where T : BaseElement
        {
            if (elementsList != null) m_ElementLists.Add(elementsList.ToList());
            return elementsList;
        }

        public BaseAttribute SetCustomAttribute(string name, string value)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var attr = new AttributeString(this, name);
            attr.Set(value);
            m_CustomAttributes[name] = attr;
            return attr;
        }

        public BaseAttribute GetCustomAttribute(string name)
        {
            return (name != null && m_CustomAttributes.TryGetValue(name, out var attr)) ? attr : null;
        }

        public void RemoveCustomAttribute(string name)
        {
            if (name != null) m_CustomAttributes.Remove(name);
        }

        public BaseElement AddCustomElement(string elementName, Dictionary<string, string> attributes = null)
        {
            var el = new BaseElement(elementName);
            if (attributes != null)
            {
                foreach (var kv in attributes)
                    el.SetCustomAttribute(kv.Key, kv.Value);
            }
            m_CustomElements.AddElement(el);
            return el;
        }

        public List<BaseAttribute> GetAllAttributes()
        {
            var result = new List<BaseAttribute>();
            foreach (var attr in m_DefaultAttributes.Values)
            {
                if (attr.Value != null) result.Add(attr);
            }
            foreach (var attr in m_CustomAttributes.Values)
            {
                if (attr.Value != null) result.Add(attr);
            }
            return result;
        }

        internal virtual void WriteXml(XmlDocument doc, XmlElement parent, Dictionary<string, string> namespaces, bool ensureAndroidXmlns = false)
        {
            var el = doc.CreateElement(m_ElementName);
            var activeNamespaces = CollectNamespaces(namespaces);
            if (ensureAndroidXmlns && !HasCustomOrDefaultAttribute("xmlns:android"))
                SetXmlAttr(doc, el, "xmlns:android", AndroidManifestUtils.AndroidNamespaceUri, activeNamespaces);
            WriteAttributesTo(doc, el, activeNamespaces);
            WriteChildrenTo(doc, el, activeNamespaces);
            if (parent == null) doc.AppendChild(el);
            else parent.AppendChild(el);
        }

        bool HasCustomOrDefaultAttribute(string name)
        {
            return (m_CustomAttributes.TryGetValue(name, out var c) && c.Value != null)
                || (m_DefaultAttributes.TryGetValue(name, out var d) && d.Value != null);
        }

        Dictionary<string, string> CollectNamespaces(Dictionary<string, string> inherited)
        {
            Dictionary<string, string> active = inherited;
            foreach (var attr in m_CustomAttributes.Values)
            {
                if (attr.Value == null || !attr.Name.StartsWith("xmlns:", StringComparison.Ordinal)) continue;
                var prefix = attr.Name.Substring("xmlns:".Length);
                if (string.IsNullOrEmpty(prefix)) continue;
                if (ReferenceEquals(active, inherited))
                    active = new Dictionary<string, string>(inherited, StringComparer.Ordinal);
                active[prefix] = attr.Value;
            }
            foreach (var attr in m_DefaultAttributes.Values)
            {
                if (attr.Value == null || !attr.Name.StartsWith("xmlns:", StringComparison.Ordinal)) continue;
                var prefix = attr.Name.Substring("xmlns:".Length);
                if (string.IsNullOrEmpty(prefix)) continue;
                if (ReferenceEquals(active, inherited))
                    active = new Dictionary<string, string>(inherited, StringComparer.Ordinal);
                active[prefix] = attr.Value;
            }
            return active;
        }

        internal void WriteAttributesTo(XmlDocument doc, XmlElement el, Dictionary<string, string> namespaces)
        {
            foreach (var attr in m_CustomAttributes.Values)
            {
                if (attr.Value == null) continue;
                SetXmlAttr(doc, el, attr.Name, attr.Value, namespaces);
            }
            foreach (var attr in m_DefaultAttributes.Values)
            {
                if (attr.Value == null) continue;
                SetXmlAttr(doc, el, attr.Name, attr.Value, namespaces);
            }
        }

        internal virtual void WriteChildrenTo(XmlDocument doc, XmlElement el, Dictionary<string, string> namespaces)
        {
            foreach (var list in m_ElementLists)
            {
                foreach (var item in list)
                {
                    if (item is BaseElement child)
                        child.WriteXml(doc, el, namespaces);
                }
            }
            foreach (var custom in m_CustomElements)
                custom.WriteXml(doc, el, namespaces);
        }

        static void SetXmlAttr(XmlDocument doc, XmlElement el, string name, string value, Dictionary<string, string> namespaces)
        {
            if (name.StartsWith("xmlns:", StringComparison.Ordinal))
            {
                var prefix = name.Substring("xmlns:".Length);
                var nsAttr = doc.CreateAttribute("xmlns", prefix, "http://www.w3.org/2000/xmlns/");
                nsAttr.Value = value;
                el.Attributes.Append(nsAttr);
                return;
            }
            int colon = name.IndexOf(':');
            if (colon > 0 && colon + 1 < name.Length)
            {
                var prefix = name.Substring(0, colon);
                var local = name.Substring(colon + 1);
                if (namespaces.TryGetValue(prefix, out var nsUri) && !string.IsNullOrEmpty(nsUri))
                {
                    var attr = doc.CreateAttribute(prefix, local, nsUri);
                    attr.Value = value;
                    el.Attributes.Append(attr);
                    return;
                }
            }
            el.SetAttribute(name, value);
        }
    }

    public unsafe sealed partial class AndroidManifestFile : ICloneable
    {
        Manifest m_Manifest;

        public AndroidManifestFile()
        {
            m_Manifest = new Manifest();
        }

        public AndroidManifestFile(AndroidManifestFile androidManifestFile)
        {
            m_Manifest = androidManifestFile?.m_Manifest != null
                ? new Manifest(androidManifestFile.m_Manifest)
                : new Manifest();
        }

        object ICloneable.Clone() => Clone();
        internal AndroidManifestFile Clone() => new AndroidManifestFile(this);

        public Manifest Manifest
        {
            get => m_Manifest ?? (m_Manifest = new Manifest());
            internal set => m_Manifest = value;
        }
    }

    public unsafe sealed partial class Manifest : BaseElement
    {
        Application m_Application;
        ElementsList<UsesPermission> m_UsesPermissionList;
        ElementsList<UsesPermissionSdk23> m_UsesPermissionSdk23List;
        AttributesContainer m_Attributes;

        public Manifest() : base("manifest")
        {
            m_Attributes = new AttributesContainer(this);
            m_Application = new Application { Parent = this };
            m_UsesPermissionList = AddElementsList(new ElementsList<UsesPermission>(this));
            m_UsesPermissionSdk23List = AddElementsList(new ElementsList<UsesPermissionSdk23>(this));
        }

        public Manifest(Manifest manifest) : this()
        {
            if (manifest == null) return;
            CopyDefaultAttributesFrom(manifest);
            CopyCustomStateFrom(manifest);
            m_Application = manifest.m_Application != null
                ? new Application(manifest.m_Application) { Parent = this }
                : new Application { Parent = this };
            foreach (var p in manifest.m_UsesPermissionList)
                m_UsesPermissionList.AddElement(new UsesPermission(p));
            foreach (var p in manifest.m_UsesPermissionSdk23List)
                m_UsesPermissionSdk23List.AddElement(new UsesPermissionSdk23(p));
        }

        internal override BaseElement Clone() => new Manifest(this);

        public Application Application
        {
            get => m_Application ?? (m_Application = new Application { Parent = this });
            internal set => m_Application = value;
        }

        public ElementsList<UsesPermission> UsesPermissionList
        {
            get => m_UsesPermissionList;
            internal set => m_UsesPermissionList = value;
        }

        public ElementsList<UsesPermissionSdk23> UsesPermissionSdk23List
        {
            get => m_UsesPermissionSdk23List;
            internal set => m_UsesPermissionSdk23List = value;
        }

        public AttributesContainer Attributes => m_Attributes;

        public UsesPermission AddUsesPermission(string name)
        {
            var perm = new UsesPermission();
            perm.Attributes.Name.Set(name);
            m_UsesPermissionList.AddElement(perm);
            return perm;
        }

        public UsesPermissionSdk23 AddUsesPermissionSdk23(string name)
        {
            var perm = new UsesPermissionSdk23();
            perm.Attributes.Name.Set(name);
            m_UsesPermissionSdk23List.AddElement(perm);
            return perm;
        }

        internal override void WriteChildrenTo(XmlDocument doc, XmlElement el, Dictionary<string, string> namespaces)
        {
            if (m_Application != null)
                m_Application.WriteXml(doc, el, namespaces);
            base.WriteChildrenTo(doc, el, namespaces);
        }

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Package;
            readonly AttributeString m_VersionName;
            readonly AttributeInteger m_VersionCode;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Package = parent.AddDefaultAttribute(new AttributeString(parent, "package"));
                m_VersionName = parent.AddDefaultAttribute(new AttributeString(parent, "android:versionName"));
                m_VersionCode = parent.AddDefaultAttribute(new AttributeInteger(parent, "android:versionCode"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Package.Value != null) m_Package.UpdateValue(container.m_Package.Value);
                if (container.m_VersionName.Value != null) m_VersionName.UpdateValue(container.m_VersionName.Value);
                if (container.m_VersionCode.Value != null) m_VersionCode.UpdateValue(container.m_VersionCode.Value);
            }

            [Obsolete("Setting the Package attribute in manifests has been deprecated. Set the namespace in Gradle files instead using Unity.Android.Gradle.ModuleBuildGradleFile.Namespace")]
            public AttributeString Package => m_Package;
            public AttributeString VersionName => m_VersionName;
            public AttributeInteger VersionCode => m_VersionCode;
        }
    }

    public unsafe sealed partial class Application : BaseElement
    {
        readonly AttributesContainer m_Attributes;
        ElementsList<Receiver> m_ReceiverList;
        ElementsList<MetaData> m_MetaDataList;
        ElementsList<Activity> m_ActivityList;

        public Application() : base("application")
        {
            m_Attributes = new AttributesContainer(this);
            m_ReceiverList = AddElementsList(new ElementsList<Receiver>(this));
            m_MetaDataList = AddElementsList(new ElementsList<MetaData>(this));
            m_ActivityList = AddElementsList(new ElementsList<Activity>(this));
        }

        public Application(Application application) : this()
        {
            if (application == null) return;
            CopyDefaultAttributesFrom(application);
            CopyCustomStateFrom(application);
            foreach (var r in application.m_ReceiverList)
                m_ReceiverList.AddElement(new Receiver(r));
            foreach (var m in application.m_MetaDataList)
                m_MetaDataList.AddElement(new MetaData(m));
            foreach (var a in application.m_ActivityList)
                m_ActivityList.AddElement(new Activity(a));
        }

        internal override BaseElement Clone() => new Application(this);

        public AttributesContainer Attributes => m_Attributes;
        public ElementsList<Receiver> ReceiverList { get => m_ReceiverList; internal set => m_ReceiverList = value; }
        public ElementsList<MetaData> MetaDataList { get => m_MetaDataList; internal set => m_MetaDataList = value; }
        public ElementsList<Activity> ActivityList { get => m_ActivityList; internal set => m_ActivityList = value; }

        public Receiver AddReceiver(string name)
        {
            var r = new Receiver();
            r.Attributes.Name.Set(name);
            m_ReceiverList.AddElement(r);
            return r;
        }

        public Activity AddActivity(string name)
        {
            var a = new Activity();
            a.Attributes.Name.Set(name);
            m_ActivityList.AddElement(a);
            return a;
        }

        public void AddMetaDataValue(string name, string value)
        {
            var md = new MetaData();
            md.Attributes.Name.Set(name);
            md.Attributes.Value.Set(value);
            m_MetaDataList.AddElement(md);
        }

        public void AddMetaDataResource(string name, string resource)
        {
            var md = new MetaData();
            md.Attributes.Name.Set(name);
            md.Attributes.Resource.Set(resource);
            m_MetaDataList.AddElement(md);
        }

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;
            readonly AttributeString m_Label;
            readonly AttributeBoolean m_Debuggable;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
                m_Label = parent.AddDefaultAttribute(new AttributeString(parent, "android:label"));
                m_Debuggable = parent.AddDefaultAttribute(new AttributeBoolean(parent, "android:debuggable"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
                if (container.m_Label.Value != null) m_Label.UpdateValue(container.m_Label.Value);
                if (container.m_Debuggable.Value != null) m_Debuggable.UpdateValue(container.m_Debuggable.Value);
            }

            public AttributeString Name => m_Name;
            public AttributeString Label => m_Label;
            public AttributeBoolean Debuggable => m_Debuggable;
        }
    }

    public unsafe sealed partial class Activity : BaseElement
    {
        readonly AttributesContainer m_Attributes;
        ElementsList<IntentFilter> m_IntentFilterList;
        ElementsList<MetaData> m_MetaDataList;

        public Activity() : base("activity")
        {
            m_Attributes = new AttributesContainer(this);
            m_IntentFilterList = AddElementsList(new ElementsList<IntentFilter>(this));
            m_MetaDataList = AddElementsList(new ElementsList<MetaData>(this));
        }

        public Activity(Activity activity) : this()
        {
            if (activity == null) return;
            CopyDefaultAttributesFrom(activity);
            CopyCustomStateFrom(activity);
            foreach (var f in activity.m_IntentFilterList)
                m_IntentFilterList.AddElement(new IntentFilter(f));
            foreach (var m in activity.m_MetaDataList)
                m_MetaDataList.AddElement(new MetaData(m));
        }

        internal override BaseElement Clone() => new Activity(this);

        public AttributesContainer Attributes => m_Attributes;
        public ElementsList<IntentFilter> IntentFilterList { get => m_IntentFilterList; internal set => m_IntentFilterList = value; }
        public ElementsList<MetaData> MetaDataList { get => m_MetaDataList; internal set => m_MetaDataList = value; }

        public void AddMetaDataValue(string name, string value)
        {
            var md = new MetaData();
            md.Attributes.Name.Set(name);
            md.Attributes.Value.Set(value);
            m_MetaDataList.AddElement(md);
        }

        public void AddMetaDataResource(string name, string resource)
        {
            var md = new MetaData();
            md.Attributes.Name.Set(name);
            md.Attributes.Resource.Set(resource);
            m_MetaDataList.AddElement(md);
        }

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;
            readonly AttributeBoolean m_Exported;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
                m_Exported = parent.AddDefaultAttribute(new AttributeBoolean(parent, "android:exported"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
                if (container.m_Exported.Value != null) m_Exported.UpdateValue(container.m_Exported.Value);
            }

            public AttributeString Name => m_Name;
            public AttributeBoolean Exported => m_Exported;
        }
    }

    public unsafe sealed partial class Receiver : BaseElement
    {
        readonly AttributesContainer m_Attributes;
        ElementsList<MetaData> m_MetaDataList;
        ElementsList<IntentFilter> m_IntentFilterList;

        public Receiver() : base("receiver")
        {
            m_Attributes = new AttributesContainer(this);
            m_MetaDataList = AddElementsList(new ElementsList<MetaData>(this));
            m_IntentFilterList = AddElementsList(new ElementsList<IntentFilter>(this));
        }

        public Receiver(Receiver receiver) : this()
        {
            if (receiver == null) return;
            CopyDefaultAttributesFrom(receiver);
            CopyCustomStateFrom(receiver);
            foreach (var m in receiver.m_MetaDataList)
                m_MetaDataList.AddElement(new MetaData(m));
            foreach (var f in receiver.m_IntentFilterList)
                m_IntentFilterList.AddElement(new IntentFilter(f));
        }

        internal override BaseElement Clone() => new Receiver(this);

        public AttributesContainer Attributes => m_Attributes;
        public ElementsList<MetaData> MetaDataList { get => m_MetaDataList; internal set => m_MetaDataList = value; }
        public ElementsList<IntentFilter> IntentFilterList { get => m_IntentFilterList; internal set => m_IntentFilterList = value; }

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;
            readonly AttributeBoolean m_Exported;
            readonly AttributeBoolean m_Enabled;
            readonly AttributeString m_Permission;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
                m_Exported = parent.AddDefaultAttribute(new AttributeBoolean(parent, "android:exported"));
                m_Enabled = parent.AddDefaultAttribute(new AttributeBoolean(parent, "android:enabled"));
                m_Permission = parent.AddDefaultAttribute(new AttributeString(parent, "android:permission"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
                if (container.m_Exported.Value != null) m_Exported.UpdateValue(container.m_Exported.Value);
                if (container.m_Enabled.Value != null) m_Enabled.UpdateValue(container.m_Enabled.Value);
                if (container.m_Permission.Value != null) m_Permission.UpdateValue(container.m_Permission.Value);
            }

            public AttributeString Name => m_Name;
            public AttributeBoolean Exported => m_Exported;
            public AttributeBoolean Enabled => m_Enabled;
            public AttributeString Permission => m_Permission;
        }
    }

    public unsafe sealed partial class IntentFilter : BaseElement
    {
        readonly AttributesContainer m_Attributes;
        ElementsList<Action> m_ActionList;
        ElementsList<Category> m_CategoryList;

        public IntentFilter() : base("intent-filter")
        {
            m_Attributes = new AttributesContainer(this);
            m_ActionList = AddElementsList(new ElementsList<Action>(this));
            m_CategoryList = AddElementsList(new ElementsList<Category>(this));
        }

        public IntentFilter(IntentFilter intentFilter) : this()
        {
            if (intentFilter == null) return;
            CopyDefaultAttributesFrom(intentFilter);
            CopyCustomStateFrom(intentFilter);
            foreach (var a in intentFilter.m_ActionList)
                m_ActionList.AddElement(new Action(a));
            foreach (var c in intentFilter.m_CategoryList)
                m_CategoryList.AddElement(new Category(c));
        }

        internal override BaseElement Clone() => new IntentFilter(this);

        public AttributesContainer Attributes => m_Attributes;
        public ElementsList<Action> ActionList { get => m_ActionList; internal set => m_ActionList = value; }
        public ElementsList<Category> CategoryList { get => m_CategoryList; internal set => m_CategoryList = value; }

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeInteger m_Priority;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Priority = parent.AddDefaultAttribute(new AttributeInteger(parent, "android:priority"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Priority.Value != null) m_Priority.UpdateValue(container.m_Priority.Value);
            }

            public AttributeInteger Priority => m_Priority;
        }
    }

    public unsafe sealed partial class Action : BaseElement
    {
        readonly AttributesContainer m_Attributes;

        public Action() : base("action")
        {
            m_Attributes = new AttributesContainer(this);
        }

        public Action(Action action) : this()
        {
            if (action == null) return;
            CopyDefaultAttributesFrom(action);
            CopyCustomStateFrom(action);
        }

        internal override BaseElement Clone() => new Action(this);

        public AttributesContainer Attributes => m_Attributes;

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
            }

            public AttributeString Name => m_Name;
        }
    }

    public unsafe sealed partial class Category : BaseElement
    {
        readonly AttributesContainer m_Attributes;

        public Category() : base("category")
        {
            m_Attributes = new AttributesContainer(this);
        }

        public Category(Category category) : this()
        {
            if (category == null) return;
            CopyDefaultAttributesFrom(category);
            CopyCustomStateFrom(category);
        }

        internal override BaseElement Clone() => new Category(this);

        public AttributesContainer Attributes => m_Attributes;

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
            }

            public AttributeString Name => m_Name;
        }
    }

    public unsafe sealed partial class MetaData : BaseElement
    {
        readonly AttributesContainer m_Attributes;

        public MetaData() : base("meta-data")
        {
            m_Attributes = new AttributesContainer(this);
        }

        public MetaData(MetaData metaData) : this()
        {
            if (metaData == null) return;
            CopyDefaultAttributesFrom(metaData);
            CopyCustomStateFrom(metaData);
        }

        internal override BaseElement Clone() => new MetaData(this);

        public AttributesContainer Attributes => m_Attributes;

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;
            readonly AttributeString m_Value;
            readonly AttributeString m_Resource;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
                m_Value = parent.AddDefaultAttribute(new AttributeString(parent, "android:value"));
                m_Resource = parent.AddDefaultAttribute(new AttributeString(parent, "android:resource"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
                if (container.m_Value.Value != null) m_Value.UpdateValue(container.m_Value.Value);
                if (container.m_Resource.Value != null) m_Resource.UpdateValue(container.m_Resource.Value);
            }

            public AttributeString Name => m_Name;
            public AttributeString Value => m_Value;
            public AttributeString Resource => m_Resource;
        }
    }

    public unsafe sealed partial class UsesPermission : BaseElement
    {
        readonly AttributesContainer m_Attributes;

        public UsesPermission() : base("uses-permission")
        {
            m_Attributes = new AttributesContainer(this);
        }

        public UsesPermission(UsesPermission usesPermission) : this()
        {
            if (usesPermission == null) return;
            CopyDefaultAttributesFrom(usesPermission);
            CopyCustomStateFrom(usesPermission);
        }

        internal override BaseElement Clone() => new UsesPermission(this);

        public AttributesContainer Attributes => m_Attributes;

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;
            readonly AttributeInteger m_MaxSdkVersion;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
                m_MaxSdkVersion = parent.AddDefaultAttribute(new AttributeInteger(parent, "android:maxSdkVersion"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
                if (container.m_MaxSdkVersion.Value != null) m_MaxSdkVersion.UpdateValue(container.m_MaxSdkVersion.Value);
            }

            public AttributeString Name => m_Name;
            public AttributeInteger MaxSdkVersion => m_MaxSdkVersion;
        }
    }

    public unsafe sealed partial class UsesPermissionSdk23 : BaseElement
    {
        readonly AttributesContainer m_Attributes;

        public UsesPermissionSdk23() : base("uses-permission-sdk-23")
        {
            m_Attributes = new AttributesContainer(this);
        }

        public UsesPermissionSdk23(UsesPermissionSdk23 usesPermissionSdk23) : this()
        {
            if (usesPermissionSdk23 == null) return;
            CopyDefaultAttributesFrom(usesPermissionSdk23);
            CopyCustomStateFrom(usesPermissionSdk23);
        }

        internal override BaseElement Clone() => new UsesPermissionSdk23(this);

        public AttributesContainer Attributes => m_Attributes;

        public unsafe sealed partial class AttributesContainer : BaseAttributesContainer
        {
            readonly AttributeString m_Name;
            readonly AttributeInteger m_MaxSdkVersion;

            internal AttributesContainer(BaseElement parent) : base(parent)
            {
                m_Name = parent.AddDefaultAttribute(new AttributeString(parent, "android:name"));
                m_MaxSdkVersion = parent.AddDefaultAttribute(new AttributeInteger(parent, "android:maxSdkVersion"));
            }

            internal AttributesContainer(BaseElement parent, AttributesContainer container) : this(parent)
            {
                if (container == null) return;
                if (container.m_Name.Value != null) m_Name.UpdateValue(container.m_Name.Value);
                if (container.m_MaxSdkVersion.Value != null) m_MaxSdkVersion.UpdateValue(container.m_MaxSdkVersion.Value);
            }

            public AttributeString Name => m_Name;
            public AttributeInteger MaxSdkVersion => m_MaxSdkVersion;
        }
    }

    internal unsafe static partial class AndroidManifestUtils
    {
        internal const string AndroidNamespaceUri = "http://schemas.android.com/apk/res/android";
        internal const string ToolsNamespaceUri = "http://schemas.android.com/tools";

        internal static string GetXmlString(AndroidManifestFile manifestFile)
        {
            if (manifestFile?.Manifest == null) return string.Empty;
            var doc = new XmlDocument();
            doc.AppendChild(doc.CreateXmlDeclaration("1.0", "utf-8", null));
            var namespaces = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["android"] = AndroidNamespaceUri,
                ["tools"] = ToolsNamespaceUri,
            };
            manifestFile.Manifest.WriteXml(doc, null, namespaces, ensureAndroidXmlns: true);

            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                OmitXmlDeclaration = false,
                Encoding = new UTF8Encoding(false),
            };
            using (var writer = XmlWriter.Create(sb, settings))
            {
                doc.Save(writer);
            }
            // XmlWriter over StringBuilder emits encoding="utf-16"; normalize to utf-8.
            return sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
        }
    }
}
