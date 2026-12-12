using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    public enum ClipAnimationMaskType
    {
        CreateFromThisModel = 0,
        CopyFromOther = 1,
        None = 3,
    }

    public partial struct ClipAnimationInfoCurve
    {
        public string name;
        public AnimationCurve curve;
    }

    /// <summary>An imported model's animation clip specification (<see cref="ModelImporter.clipAnimations"/>
    /// and <see cref="ModelImporter.defaultClipAnimations"/>; matches Unity 6000.0.71f1,
    /// <c>tests/projects/assetpostprocessors2</c>).</summary>
    [Serializable]
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public sealed partial class ModelImporterClipAnimation
    {
        internal long m_InternalId;
        internal YNode m_SourceNode;
        internal ObjectRef m_MaskSourceRef;
        internal bool m_MaskSourceLoaded;
        AvatarMask m_MaskSource;
        AnimationEvent[] m_Events;
        internal Dictionary<AnimationEvent, ObjectRef> m_UnresolvedEventRefs;

        public ModelImporterClipAnimation() { }

        public string takeName { get; set; }
        public string name { get; set; }
        public float firstFrame { get; set; }
        public float lastFrame { get; set; }
        public WrapMode wrapMode { get; set; }
        public bool loop { get; set; }
        public float rotationOffset { get; set; }
        public float heightOffset { get; set; }
        public float cycleOffset { get; set; }
        public bool loopTime { get; set; }
        public bool loopPose { get; set; }
        public bool lockRootRotation { get; set; }
        public bool lockRootHeightY { get; set; }
        public bool lockRootPositionXZ { get; set; }
        public bool keepOriginalOrientation { get; set; }
        public bool keepOriginalPositionY { get; set; }
        public bool keepOriginalPositionXZ { get; set; }
        public bool heightFromFeet { get; set; }
        public bool mirror { get; set; }
        public ClipAnimationMaskType maskType { get; set; } = ClipAnimationMaskType.None;
        public AvatarMask maskSource
        {
            get
            {
                if (!m_MaskSourceLoaded && !m_MaskSourceRef.IsNull && Native.IsReady)
                {
                    m_MaskSourceLoaded = true;
                    m_MaskSource = AssetDatabaseRuntime.Load(m_MaskSourceRef.Guid, m_MaskSourceRef.FileId, typeof(AvatarMask)) as AvatarMask;
                }
                return m_MaskSource;
            }
            set
            {
                m_MaskSource = value;
                m_MaskSourceLoaded = true;
                if (value != null && AssetDatabaseRuntime.TryGetLocation(value, out var guid, out var fileId))
                    m_MaskSourceRef = new ObjectRef(fileId, guid, 2);
                else
                    m_MaskSourceRef = default;
            }
        }
        public AnimationEvent[] events
        {
            get => m_Events ?? throw new ArgumentNullException(nameof(events));
            set => m_Events = value;
        }
        public ClipAnimationInfoCurve[] curves { get; set; }
        public bool maskNeedsUpdating
        {
            get
            {
                Stubs.Ignored("UnityEditor.ModelImporterClipAnimation.maskNeedsUpdating", "mask update tracking is not implemented yet");
                return false;
            }
        }
        public float additiveReferencePoseFrame { get; set; }
        public bool hasAdditiveReferencePose { get; set; }

        public override bool Equals(object o)
        {
            if (o is not ModelImporterClipAnimation other) return false;
            return takeName == other.takeName
                && name == other.name
                && firstFrame == other.firstFrame
                && lastFrame == other.lastFrame
                && wrapMode == other.wrapMode
                && loop == other.loop
                && rotationOffset == other.rotationOffset
                && heightOffset == other.heightOffset
                && cycleOffset == other.cycleOffset
                && loopTime == other.loopTime
                && loopPose == other.loopPose
                && lockRootRotation == other.lockRootRotation
                && lockRootHeightY == other.lockRootHeightY
                && lockRootPositionXZ == other.lockRootPositionXZ
                && keepOriginalOrientation == other.keepOriginalOrientation
                && keepOriginalPositionY == other.keepOriginalPositionY
                && keepOriginalPositionXZ == other.keepOriginalPositionXZ
                && heightFromFeet == other.heightFromFeet
                && mirror == other.mirror
                && maskType == other.maskType
                && ReferenceEquals(maskSource, other.maskSource)
                && additiveReferencePoseFrame == other.additiveReferencePoseFrame
                && hasAdditiveReferencePose == other.hasAdditiveReferencePose;
        }

        public override int GetHashCode() => (name ?? "").GetHashCode(StringComparison.Ordinal);

        internal static ModelImporterClipAnimation FromNode(YNode item)
        {
            var name = item.Get("name")?.AsString() ?? "";
            var take = item.Get("takeName")?.AsString();
            var maskRef = item.Ref("maskSource");
            var clip = new ModelImporterClipAnimation
            {
                m_InternalId = item.Long("internalID"),
                m_SourceNode = MetaSettings.Clone(item),
                m_MaskSourceRef = maskRef,
                m_MaskSourceLoaded = maskRef.IsNull,
                name = name,
                takeName = string.IsNullOrEmpty(take) ? name : take,
                firstFrame = item.Float("firstFrame"),
                lastFrame = item.Float("lastFrame"),
                wrapMode = (WrapMode)item.Int("wrapMode"),
                loop = item.Bool("loop"),
                rotationOffset = item.Float("orientationOffsetY"),
                heightOffset = item.Float("level"),
                cycleOffset = item.Float("cycleOffset"),
                loopTime = item.Bool("loopTime"),
                loopPose = item.Bool("loopBlend"),
                lockRootRotation = item.Bool("loopBlendOrientation"),
                lockRootHeightY = item.Bool("loopBlendPositionY"),
                lockRootPositionXZ = item.Bool("loopBlendPositionXZ"),
                keepOriginalOrientation = item.Bool("keepOriginalOrientation"),
                keepOriginalPositionY = item.Bool("keepOriginalPositionY", true),
                keepOriginalPositionXZ = item.Bool("keepOriginalPositionXZ"),
                heightFromFeet = item.Bool("heightFromFeet"),
                mirror = item.Bool("mirror"),
                maskType = (ClipAnimationMaskType)item.Int("maskType", (int)ClipAnimationMaskType.None),
                hasAdditiveReferencePose = item.Bool("hasAdditiveReferencePose"),
                additiveReferencePoseFrame = item.Float("additiveReferencePoseFrame"),
                events = Array.Empty<AnimationEvent>(),
                curves = Array.Empty<ClipAnimationInfoCurve>(),
            };
            if (item.Get("events") is { Kind: YKind.Seq } evSeq && evSeq.Items.Length > 0)
            {
                var evs = new AnimationEvent[evSeq.Items.Length];
                Dictionary<AnimationEvent, ObjectRef> unresolvedRefs = null;
                for (int i = 0; i < evSeq.Items.Length; i++)
                {
                    var e = evSeq.Items[i];
                    var objRef = e.Ref("objectReferenceParameter");
                    Object objParam = !objRef.IsNull && Native.IsReady
                        ? AssetDatabaseRuntime.Load(objRef.Guid, objRef.FileId, typeof(Object))
                        : null;
                    var animEvent = new AnimationEvent
                    {
                        time = e.Float("time"),
                        functionName = e.Str("functionName"),
                        stringParameter = e.Str("data"),
                        floatParameter = e.Float("floatParameter"),
                        intParameter = e.Int("intParameter"),
                        objectReferenceParameter = objParam,
                    };
                    evs[i] = animEvent;
                    if (!objRef.IsNull && objParam == null)
                    {
                        unresolvedRefs ??= new Dictionary<AnimationEvent, ObjectRef>(ReferenceEqualityComparer.Instance);
                        unresolvedRefs[animEvent] = objRef;
                    }
                }
                clip.events = evs;
                clip.m_UnresolvedEventRefs = unresolvedRefs;
            }
            if (item.Get("curves") is { Kind: YKind.Seq } curveSeq && curveSeq.Items.Length > 0)
            {
                var curves = new ClipAnimationInfoCurve[curveSeq.Items.Length];
                for (int i = 0; i < curveSeq.Items.Length; i++)
                {
                    var c = curveSeq.Items[i];
                    var curveMap = c.Get("curve");
                    var keySeq = (curveMap?.Get("curve")?.Kind == YKind.Seq ? curveMap.Get("curve").Items : null)
                        ?? (curveMap?.Get("m_Curve")?.Kind == YKind.Seq ? curveMap.Get("m_Curve").Items : null)
                        ?? Array.Empty<YNode>();
                    var keys = new Keyframe[keySeq.Length];
                    for (int k = 0; k < keySeq.Length; k++)
                    {
                        var kn = keySeq[k];
                        keys[k] = new Keyframe(
                            kn.Float("time"),
                            kn.Float("value"),
                            kn.Float("inSlope"),
                            kn.Float("outSlope"),
                            kn.Float("inWeight", 1f / 3f),
                            kn.Float("outWeight", 1f / 3f))
                        {
                            weightedMode = (WeightedMode)kn.Int("weightedMode"),
                        };
                    }
                    var animCurve = new AnimationCurve(keys)
                    {
                        preWrapMode = FromInfinity(curveMap?.Int("preInfinity", 2) ?? 2),
                        postWrapMode = FromInfinity(curveMap?.Int("postInfinity", 2) ?? 2),
                    };
                    curves[i] = new ClipAnimationInfoCurve
                    {
                        name = c.Str("name"),
                        curve = animCurve,
                    };
                }
                clip.curves = curves;
            }
            return clip;
        }

        static WrapMode FromInfinity(int infinity) => infinity switch
        {
            0 => WrapMode.Loop,
            1 => WrapMode.PingPong,
            _ => WrapMode.ClampForever,
        };

        static int ToInfinity(WrapMode mode) => mode switch
        {
            WrapMode.Loop => 0,
            WrapMode.PingPong => 1,
            _ => 2,
        };

        static YNode RefNode(ObjectRef r)
        {
            if (r.IsNull)
            {
                return new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "fileID" },
                    Values = new[] { YNode.MakeScalar("0") },
                };
            }
            return new YNode
            {
                Kind = YKind.Map,
                Keys = new[] { "fileID", "guid", "type" },
                Values = new[]
                {
                    YNode.MakeScalar(r.FileId.ToString(CultureInfo.InvariantCulture)),
                    YNode.MakeScalar(r.Guid ?? ""),
                    YNode.MakeScalar((r.Type != 0 ? r.Type : 2).ToString(CultureInfo.InvariantCulture)),
                },
            };
        }

        internal YNode ToNode()
        {
            var map = m_SourceNode != null && m_SourceNode.Kind == YKind.Map
                ? MetaSettings.Clone(m_SourceNode)
                : new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
            void Set(string k, YNode v) => MetaSettings.SetDirectNode(map, k, v);
            void SetStr(string k, string v) => Set(k, YNode.MakeScalar(v ?? ""));
            void SetInt(string k, long v) => Set(k, YNode.MakeScalar(v.ToString(CultureInfo.InvariantCulture)));
            void SetBool(string k, bool v) => Set(k, YNode.MakeScalar(v ? "1" : "0"));
            void SetFloat(string k, float v) => Set(k, YNode.MakeScalar(v.ToString("R", CultureInfo.InvariantCulture)));

            if (map.Get("serializedVersion") == null) SetInt("serializedVersion", 16);
            SetStr("name", name);
            SetStr("takeName", string.IsNullOrEmpty(takeName) ? name : takeName);
            SetInt("internalID", m_InternalId);
            SetFloat("firstFrame", firstFrame);
            SetFloat("lastFrame", lastFrame);
            SetInt("wrapMode", (int)wrapMode);
            SetFloat("orientationOffsetY", rotationOffset);
            SetFloat("level", heightOffset);
            SetFloat("cycleOffset", cycleOffset);
            SetBool("loop", loop);
            SetBool("hasAdditiveReferencePose", hasAdditiveReferencePose);
            SetBool("loopTime", loopTime);
            SetBool("loopBlend", loopPose);
            SetBool("loopBlendOrientation", lockRootRotation);
            SetBool("loopBlendPositionY", lockRootHeightY);
            SetBool("loopBlendPositionXZ", lockRootPositionXZ);
            SetBool("keepOriginalOrientation", keepOriginalOrientation);
            SetBool("keepOriginalPositionY", keepOriginalPositionY);
            SetBool("keepOriginalPositionXZ", keepOriginalPositionXZ);
            SetBool("heightFromFeet", heightFromFeet);
            SetBool("mirror", mirror);
            SetInt("maskType", (int)maskType);
            if (!m_MaskSourceRef.IsNull || map.Get("maskSource") != null)
                Set("maskSource", RefNode(m_MaskSourceRef));
            SetFloat("additiveReferencePoseFrame", additiveReferencePoseFrame);
            if (m_Events != null && m_Events.Length > 0)
            {
                var evItems = new List<YNode>(m_Events.Length);
                for (int i = 0; i < m_Events.Length; i++)
                {
                    var e = m_Events[i];
                    if (e == null) continue;
                    ObjectRef objRef = default;
                    if (e.objectReferenceParameter != null && AssetDatabaseRuntime.TryGetLocation(e.objectReferenceParameter, out var guid, out var fileId))
                        objRef = new ObjectRef(fileId, guid, 2);
                    else if (e.objectReferenceParameter == null && m_UnresolvedEventRefs != null
                        && m_UnresolvedEventRefs.TryGetValue(e, out var unresolvedRef))
                        objRef = unresolvedRef;
                    evItems.Add(new YNode
                    {
                        Kind = YKind.Map,
                        Keys = new[] { "time", "functionName", "data", "floatParameter", "intParameter", "messageOptions", "objectReferenceParameter" },
                        Values = new[]
                        {
                            YNode.MakeScalar(e.time.ToString("R", CultureInfo.InvariantCulture)),
                            YNode.MakeScalar(e.functionName ?? ""),
                            YNode.MakeScalar(e.stringParameter ?? ""),
                            YNode.MakeScalar(e.floatParameter.ToString("R", CultureInfo.InvariantCulture)),
                            YNode.MakeScalar(e.intParameter.ToString(CultureInfo.InvariantCulture)),
                            YNode.MakeScalar("0"),
                            RefNode(objRef),
                        },
                    });
                }
                Set("events", new YNode { Kind = YKind.Seq, Items = evItems.ToArray() });
            }
            else
            {
                Set("events", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() });
            }
            if (curves != null && curves.Length > 0)
            {
                var curveItems = new YNode[curves.Length];
                for (int i = 0; i < curves.Length; i++)
                {
                    var c = curves[i];
                    var keys = c.curve?.keys ?? Array.Empty<Keyframe>();
                    var keyNodes = new YNode[keys.Length];
                    for (int k = 0; k < keys.Length; k++)
                    {
                        var kf = keys[k];
                        keyNodes[k] = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "serializedVersion", "time", "value", "inSlope", "outSlope", "tangentMode", "weightedMode", "inWeight", "outWeight" },
                            Values = new[]
                            {
                                YNode.MakeScalar("3"),
                                YNode.MakeScalar(kf.time.ToString("R", CultureInfo.InvariantCulture)),
                                YNode.MakeScalar(kf.value.ToString("R", CultureInfo.InvariantCulture)),
                                YNode.MakeScalar(kf.inTangent.ToString("R", CultureInfo.InvariantCulture)),
                                YNode.MakeScalar(kf.outTangent.ToString("R", CultureInfo.InvariantCulture)),
                                YNode.MakeScalar("0"),
                                YNode.MakeScalar(((int)kf.weightedMode).ToString(CultureInfo.InvariantCulture)),
                                YNode.MakeScalar(kf.inWeight.ToString("R", CultureInfo.InvariantCulture)),
                                YNode.MakeScalar(kf.outWeight.ToString("R", CultureInfo.InvariantCulture)),
                            },
                        };
                    }
                    var innerCurve = new YNode
                    {
                        Kind = YKind.Map,
                        Keys = new[] { "serializedVersion", "curve", "preInfinity", "postInfinity", "rotationOrder" },
                        Values = new[]
                        {
                            YNode.MakeScalar("2"),
                            new YNode { Kind = YKind.Seq, Items = keyNodes },
                            YNode.MakeScalar(ToInfinity(c.curve?.preWrapMode ?? WrapMode.ClampForever).ToString(CultureInfo.InvariantCulture)),
                            YNode.MakeScalar(ToInfinity(c.curve?.postWrapMode ?? WrapMode.ClampForever).ToString(CultureInfo.InvariantCulture)),
                            YNode.MakeScalar("4"),
                        },
                    };
                    curveItems[i] = new YNode
                    {
                        Kind = YKind.Map,
                        Keys = new[] { "name", "curve" },
                        Values = new[] { YNode.MakeScalar(c.name ?? ""), innerCurve },
                    };
                }
                Set("curves", new YNode { Kind = YKind.Seq, Items = curveItems });
            }
            else
            {
                Set("curves", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() });
            }
            return map;
        }
    }

    public partial class ModelImporter
    {
        public ModelImporterClipAnimation[] clipAnimations
        {
            [Unbound.ImplementedIn(Compat.AssetPostprocessorParityFamily)]
            get
            {
                CheckImporterState("get_clipAnimations");
                if (!Compat.AssetPostprocessorParityMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ModelImporter.clipAnimations");
                    return Array.Empty<ModelImporterClipAnimation>();
                }
                var seq = MetaSettings.Find(m_Settings, "animations.clipAnimations");
                if (seq == null || seq.Kind != YKind.Seq || seq.Items.Length == 0)
                    return Array.Empty<ModelImporterClipAnimation>();
                var result = new ModelImporterClipAnimation[seq.Items.Length];
                for (int i = 0; i < seq.Items.Length; i++)
                    result[i] = ModelImporterClipAnimation.FromNode(seq.Items[i]);
                return result;
            }
            [Unbound.ImplementedIn(Compat.AssetPostprocessorParityFamily)]
            set
            {
                CheckImporterState("set_clipAnimations");
                if (!Compat.AssetPostprocessorParityMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ModelImporter.clipAnimations");
                    return;
                }
                var anim = MetaSettings.Find(m_Settings, "animations");
                if (anim == null || anim.Kind != YKind.Map)
                {
                    anim = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
                    MetaSettings.SetDirectNode(m_Settings, "animations", anim);
                }
                var items = value == null || value.Length == 0
                    ? Array.Empty<YNode>()
                    : Array.ConvertAll(value, c => (c ?? new ModelImporterClipAnimation()).ToNode());
                MetaSettings.SetDirectNode(anim, "clipAnimations", new YNode { Kind = YKind.Seq, Items = items });
                Changed();
            }
        }

        public ModelImporterClipAnimation[] defaultClipAnimations
        {
            [Unbound.ImplementedIn(Compat.AssetPostprocessorParityFamily)]
            get
            {
                CheckImporterState("get_defaultClipAnimations");
                if (!Compat.AssetPostprocessorParityMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ModelImporter.defaultClipAnimations");
                    return Array.Empty<ModelImporterClipAnimation>();
                }
                if (!Native.IsReady || string.IsNullOrEmpty(m_Guid))
                    return Array.Empty<ModelImporterClipAnimation>();
                try
                {
                    using var doc = JsonDocument.Parse(Native.Call("model-takes", "{\"guid\":" + JsonSerializer.Serialize(m_Guid) + "}"));
                    var takes = doc.RootElement.GetProperty("takes");
                    var list = new List<ModelImporterClipAnimation>();
                    foreach (var t in takes.EnumerateArray())
                    {
                        var takeName = t.GetProperty("name").GetString() ?? "";
                        list.Add(new ModelImporterClipAnimation
                        {
                            takeName = takeName,
                            name = takeName,
                            firstFrame = t.GetProperty("firstFrame").GetSingle(),
                            lastFrame = t.GetProperty("lastFrame").GetSingle(),
                            maskType = ClipAnimationMaskType.None,
                            keepOriginalPositionY = true,
                            events = Array.Empty<AnimationEvent>(),
                            curves = Array.Empty<ClipAnimationInfoCurve>(),
                        });
                    }
                    return list.ToArray();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: reading takes of {assetPath}: {e.Message}");
                    return Array.Empty<ModelImporterClipAnimation>();
                }
            }
        }
    }
}
