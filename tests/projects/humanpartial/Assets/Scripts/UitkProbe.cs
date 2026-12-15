using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.UIElements;

public class UitkProbe : MonoBehaviour
{
    public UIDocument document;
    public Texture2D picture;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    readonly StringBuilder m_Out = new StringBuilder();
    readonly List<UnityEngine.Object> m_Owned = new List<UnityEngine.Object>();

    T Own<T>(T obj) where T : UnityEngine.Object { m_Owned.Add(obj); return obj; }

    static readonly string[] Models =
    {
        "PartialOff",
        "PartialReduced",
        "PartialOptimal",
        "PartialLate",
        "PartialTwist",
    };

    IEnumerator Start()
    {
        var outDir = Environment.GetEnvironmentVariable("HUMAN_PARTIAL_OUT");
        if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(Application.temporaryCachePath, "humanpartial");
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, "values.jsonl");

        bool finished = false;
        try
        {
            foreach (var modelName in Models)
                RecordModel(modelName);

            m_Out.Append("{\"k\":\"complete\",\"v\":true}\n");
            finished = true;
        }
        finally
        {
            foreach (var o in m_Owned) { if (o != null) DestroyImmediate(o); }
            if (!finished) RecordStr("aborted", "true");
            File.WriteAllText(outPath, m_Out.ToString(), new UTF8Encoding(false));
#if UNITY_EDITOR
            UnityEditor.EditorApplication.Exit(0);
#else
            Application.Quit(0);
#endif
        }
        yield break;
    }

    void RecordModel(string modelName)
    {
        var prefab = Resources.Load<GameObject>(modelName);
        var clips = Resources.LoadAll<AnimationClip>(modelName)
            .Where(c => c != null && !c.name.StartsWith("__preview__", StringComparison.Ordinal))
            .OrderBy(c => c.name, StringComparer.Ordinal)
            .ToArray();
        var avatar = Resources.LoadAll<Avatar>(modelName).FirstOrDefault(a => a != null);

        RecordInt($"{modelName}.clipCount", clips.Length);
        RecordBool($"{modelName}.hasAvatar", avatar != null && avatar.isHuman);
        if (prefab == null || avatar == null) return;

        var instance = Own(Instantiate(prefab));
        var animator = instance.GetComponent<Animator>();
        if (animator == null) animator = instance.AddComponent<Animator>();
        animator.avatar = avatar;
        animator.applyRootMotion = true;

        var handler = new HumanPoseHandler(avatar, instance.transform);
        var pose = new HumanPose();

        // Key muscles to record for crisp regression checks + control diffs
        int[] checkMuscles = { 0, 1, 2, 21, 24, 39, 42, 48, 51 };

        foreach (var clip in clips)
        {
            string p = $"{modelName}.{clip.name}";
            RecordFloat($"{p}.length", clip.length);
            RecordFloat($"{p}.frameRate", clip.frameRate);
            RecordBool($"{p}.isHumanMotion", clip.isHumanMotion);
            RecordBool($"{p}.isLooping", clip.isLooping);
            RecordFloat($"{p}.eventCount", clip.events.Length);

            // Sample clip via PlayableGraph at t = 0, 0.25*len, 0.5*len, 0.75*len, len
            var graph = PlayableGraph.Create(p);
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var output = AnimationPlayableOutput.Create(graph, "anim", animator);
            var playable = AnimationClipPlayable.Create(graph, clip);
            output.SetSourcePlayable(playable);
            graph.Play();

            float len = clip.length;
            float[] sampleTimes = { 0f, len * 0.25f, len * 0.5f, len * 0.75f, len };
            for (int si = 0; si < sampleTimes.Length; si++)
            {
                instance.transform.position = Vector3.zero;
                instance.transform.rotation = Quaternion.identity;
                playable.SetTime(sampleTimes[si]);
                graph.Evaluate(0f);
                handler.GetHumanPose(ref pose);

                string sp = $"{p}.s{si}";
                RecordFloat($"{sp}.bp.x", pose.bodyPosition.x);
                RecordFloat($"{sp}.bp.y", pose.bodyPosition.y);
                RecordFloat($"{sp}.bp.z", pose.bodyPosition.z);
                // Canonicalize quaternion hemisphere for comparison
                var bq = pose.bodyRotation;
                if (bq.w < 0f || (bq.w == 0f && (bq.x < 0f || (bq.x == 0f && (bq.y < 0f || (bq.y == 0f && bq.z < 0f))))))
                    bq = new Quaternion(-bq.x, -bq.y, -bq.z, -bq.w);
                RecordFloat($"{sp}.bq.x", bq.x);
                RecordFloat($"{sp}.bq.y", bq.y);
                RecordFloat($"{sp}.bq.z", bq.z);
                RecordFloat($"{sp}.bq.w", bq.w);
                foreach (int m in checkMuscles)
                    if (m < pose.muscles.Length)
                        RecordFloat($"{sp}.m{m}", pose.muscles[m]);

                if (modelName == "PartialTwist")
                {
                    var twist = instance.transform.Find("Root/Hips/SpineHelper/Spine/LeftUpperArm/LeftUpperArmTwist");
                    if (twist != null)
                    {
                        var tq = twist.localRotation;
                        if (tq.w < 0f) tq = new Quaternion(-tq.x, -tq.y, -tq.z, -tq.w);
                        RecordFloat($"{sp}.twist.x", tq.x);
                        RecordFloat($"{sp}.twist.y", tq.y);
                        RecordFloat($"{sp}.twist.z", tq.z);
                        RecordFloat($"{sp}.twist.w", tq.w);
                    }
                }
            }
            graph.Destroy();
        }
        handler.Dispose();
    }

    void RecordBool(string k, bool v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":").Append(v ? "true" : "false").Append("}\n");
    void RecordInt(string k, int v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":").Append(v.ToString(Inv)).Append("}\n");
    void RecordFloat(string k, float v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":").Append(v.ToString("R", Inv)).Append("}\n");
    void RecordStr(string k, string v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":\"").Append(v.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\"}\n");
}
