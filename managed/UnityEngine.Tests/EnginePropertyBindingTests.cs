using System;
using System.Collections.Generic;
using UnityEditor.Animations;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class EnginePropertyBindingTests : IDisposable
    {
        readonly List<Object> m_Created = new List<Object>();

        public void Dispose()
        {
            for (int i = m_Created.Count - 1; i >= 0; i--)
                if (m_Created[i] != null) Object.DestroyImmediate(m_Created[i]);
            m_Created.Clear();
        }

        T Track<T>(T obj) where T : Object
        {
            m_Created.Add(obj);
            return obj;
        }

        [Fact]
        public void AnimationClipDrivesCameraAudioSourceLightAndReflectionProbeSerializedProperties()
        {
            var go = Track(new GameObject("AnimatedComponents"));
            var cam = go.AddComponent<Camera>();
            cam.fieldOfView = 60f;
            cam.orthographicSize = 5f;
            cam.nearClipPlane = 0.3f;
            cam.farClipPlane = 1000f;
            cam.backgroundColor = Color.black;

            var audio = go.AddComponent<AudioSource>();
            audio.volume = 1f;
            audio.panStereo = 0f;
            audio.minDistance = 1f;
            audio.maxDistance = 500f;
            audio.mute = false;

            var light = go.AddComponent<Light>();
            light.shadowStrength = 1f;
            light.shadowBias = 0.05f;

            var probe = go.AddComponent<ReflectionProbe>();
            probe.backgroundColor = Color.black;

            var clip = Track(new AnimationClip { name = "EngineProps" });
            clip.SetCurve("", typeof(Camera), "field of view", AnimationCurve.Linear(0f, 60f, 1f, 90f));
            clip.SetCurve("", typeof(Camera), "orthographic size", AnimationCurve.Linear(0f, 5f, 1f, 15f));
            clip.SetCurve("", typeof(Camera), "near clip plane", AnimationCurve.Linear(0f, 0.3f, 1f, 2.3f));
            clip.SetCurve("", typeof(Camera), "far clip plane", AnimationCurve.Linear(0f, 1000f, 1f, 200f));
            clip.SetCurve("", typeof(Camera), "m_BackGroundColor.r", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            clip.SetCurve("", typeof(AudioSource), "Pan2D", AnimationCurve.Linear(0f, 0f, 1f, -0.8f));
            clip.SetCurve("", typeof(AudioSource), "MinDistance", AnimationCurve.Linear(0f, 1f, 1f, 11f));
            clip.SetCurve("", typeof(AudioSource), "Mute", AnimationCurve.Constant(0f, 1f, 1f));
            clip.SetCurve("", typeof(Light), "m_Shadows.m_Strength", AnimationCurve.Linear(0f, 1f, 1f, 0.2f));
            clip.SetCurve("", typeof(Light), "m_Shadows.m_Bias", AnimationCurve.Linear(0f, 0.05f, 1f, 0.25f));
            clip.SetCurve("", typeof(ReflectionProbe), "m_BackGroundColor.g", AnimationCurve.Linear(0f, 0f, 1f, 0.8f));

            var ctrl = Track(new AnimatorController());
            ctrl.AddLayer("Base");
            ctrl.layers[0].stateMachine.AddState("Play").motion = clip;

            var animator = go.AddComponent<Animator>();
            animator.runtimeAnimatorController = ctrl;
            animator.Update(0f);
            animator.Update(0.5f);

            Assert.Equal(75f, cam.fieldOfView, 2);
            Assert.Equal(10f, cam.orthographicSize, 2);
            Assert.Equal(1.3f, cam.nearClipPlane, 2);
            Assert.Equal(600f, cam.farClipPlane, 1);
            Assert.Equal(0.5f, cam.backgroundColor.r, 2);
            Assert.Equal(-0.4f, audio.panStereo, 2);
            Assert.Equal(6f, audio.minDistance, 2);
            Assert.True(audio.mute);
            Assert.Equal(0.6f, light.shadowStrength, 2);
            Assert.Equal(0.15f, light.shadowBias, 2);
            Assert.Equal(0.4f, probe.backgroundColor.g, 2);
        }
    }
}
