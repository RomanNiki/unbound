using System.Collections.Generic;
using UnityEngine;
using Unbound.Box2D.Dynamics;

namespace Unbound.Runtime
{
    internal static class Physics2DJoints
    {
        static readonly List<Joint2D> s_Joints = new List<Joint2D>();
        internal static void Add(Joint2D joint)
        {
            Physics2DWorld.EnsureRegistered();
            if (!s_Joints.Contains(joint)) s_Joints.Add(joint);
            joint.m_JointDirty = true;
        }
        internal static void Release(Joint2D joint, bool preserve = false)
        {
            if (!preserve) { joint.m_SuspendedJoint = null; joint.m_SuspendedImpulse = Vector2.zero; joint.m_SuspendedTorque = joint.m_SuspendedMotor = 0f; }
            if (joint.m_Joint != null)
            {
                if (preserve)
                {
                    joint.m_SuspendedJoint = joint.m_Joint;
                    joint.m_SuspendedImpulse = Physics2DWorld.ToUnity(joint.m_Joint.GetReactionForce(1f));
                    joint.m_SuspendedTorque = joint.m_Joint.GetReactionTorque(1f);
                    if (joint.m_Joint is Unbound.Box2D.Dynamics.Joints.RevoluteJoint hinge) joint.m_SuspendedMotor = hinge.GetMotorTorque(1f);
                    else if (joint.m_Joint is Unbound.Box2D.Dynamics.Joints.WheelJoint wheel) joint.m_SuspendedMotor = wheel.GetMotorTorque(1f);
                    else if (joint.m_Joint is Unbound.Box2D.Dynamics.Joints.PrismaticJoint slider) joint.m_SuspendedMotor = slider.GetMotorForce(1f);
                }
                // A joint is in its bodies' world (each physics scene has its own).
                joint.m_Joint.BodyA.World.DestroyJoint(joint.m_Joint);
                joint.m_Joint = null;
            }
            joint.m_JointDirty = true;
        }
        internal static void Remove(Joint2D joint) { Release(joint); s_Joints.Remove(joint); }
        internal static void BeforeDestroy(Body body)
        {
            foreach (var joint in s_Joints)
                if (joint.m_Joint != null && (joint.m_Joint.BodyA == body || joint.m_Joint.BodyB == body)) Release(joint, preserve: true);
        }
        internal static void Reset()
        {
            for (int i = 0; i < s_Joints.Count; i++)
            {
                s_Joints[i].m_Joint = null;
                s_Joints[i].m_SuspendedJoint = null;
                s_Joints[i].m_JointDirty = true;
            }
            s_Joints.Clear();
            s_AfterStepPool.Clear();
        }

        /// <summary>A local physics scene is released with its world: its joints are gone with it and
        /// are made again in the physics scene their bodies join.</summary>
        internal static void Forget(Physics2DWorld.Space space)
        {
            if (space.World == null) return;
            foreach (var joint in s_Joints)
            {
                if (joint.m_Joint == null || joint.m_Joint.BodyA.World != space.World) continue;
                joint.m_Joint = null;
                joint.m_JointDirty = true;
            }
        }
        internal static void Sync()
        {
            foreach (var joint in s_Joints) Sync(joint);
        }
        /// <summary>The joints of the world about to be stepped take part when their bodies' layers do.</summary>
        internal static void SetSimulationLayers(World world, int layers)
        {
            foreach (var joint in s_Joints)
            {
                if (joint.m_Joint == null || joint.m_Joint.BodyA.World != world) continue;
                joint.m_Joint.SimulationEnabled = (layers & (1 << joint.m_GameObject.m_Layer)) != 0
                    && (joint.m_ConnectedBody == null || (layers & (1 << joint.m_ConnectedBody.m_GameObject.m_Layer)) != 0);
            }
        }
        internal static void Sync(Joint2D joint)
        {
            if (joint == null || !joint.isActiveAndEnabled) return;
            if (joint.NeedsConnectedBody && joint.m_ConnectedBody == null) { Release(joint); return; }
            var own = joint.attachedRigidbody?.m_Body;
            var other = joint.m_ConnectedBody != null ? joint.m_ConnectedBody.m_Body : null;
            if (own == null || (joint.m_ConnectedBody != null && other == null)) { Release(joint, preserve: true); return; }
            // The joint goes into its own body's world; without a connected body it holds to the
            // ground of that physics scene.
            var world = own.World;
            if (other == null) other = Physics2DWorld.GroundOf(world);
            if (other.World != world) { Release(joint, preserve: true); return; }
            if (own == other) { Release(joint); return; }
            var a = joint.ReverseBodies ? other : own; var b = joint.ReverseBodies ? own : other;
            if (joint.m_Joint != null && !joint.m_JointDirty && joint.m_Joint.BodyA == a && joint.m_Joint.BodyB == b) return;
            Release(joint);
            var def = joint.Definition(own, other);
            if (def != null)
            {
                def.BodyA = a; def.BodyB = b; def.CollideConnected = joint.m_EnableCollision; def.UserData = joint;
                joint.m_Joint = world.CreateJoint(def);
            }
            joint.m_JointDirty = false;
        }
        static readonly Stack<List<Joint2D>> s_AfterStepPool = new Stack<List<Joint2D>>();

        /// <summary>Breaks the joints of the world that was just stepped whose reaction exceeds their
        /// limits.</summary>
        internal static void AfterStep(World world, float deltaTime)
        {
            if (deltaTime <= 0f || s_Joints.Count == 0) return;
            var snapshot = s_AfterStepPool.Count > 0 ? s_AfterStepPool.Pop() : new List<Joint2D>(s_Joints.Count);
            snapshot.Clear();
            snapshot.AddRange(s_Joints);
            try
            {
                for (int i = 0; i < snapshot.Count; i++)
                {
                    var joint = snapshot[i];
                    if (joint == null || joint.m_Joint == null || !joint.m_Joint.SimulationEnabled || joint.m_BreakAction == JointBreakAction2D.Ignore) continue;
                    if (joint.m_Joint.BodyA.World != world) continue;
                    var force = joint.GetReactionForce(deltaTime);
                    var torque = joint.GetReactionTorque(deltaTime);
                    if (force.sqrMagnitude <= joint.m_BreakForce * joint.m_BreakForce && Mathf.Abs(torque) <= joint.m_BreakTorque) continue;
                    Physics2DWorld.Deliver(joint.gameObject, "OnJointBreak2D", typeof(Joint2D), joint);
                    if (joint == null) continue;
                    if (joint.m_BreakAction == JointBreakAction2D.Disable) joint.enabled = false;
                    else if (joint.m_BreakAction == JointBreakAction2D.Destroy) Object.DestroyImmediate(joint);
                }
            }
            finally
            {
                snapshot.Clear();
                s_AfterStepPool.Push(snapshot);
            }
        }
    }
}
