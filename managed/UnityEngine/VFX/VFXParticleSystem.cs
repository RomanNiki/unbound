using System;
using System.Collections.Generic;
using Unbound.Runtime.Vfx;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.VFX;

namespace Unbound.Runtime
{
    /// <summary>
    /// A particle system of an effect: the particles live in GPU buffers and are spawned,
    /// updated and reaped by the compute kernels the graph compiled to. Each step the system
    /// takes the whole particles its spawners counted, uploads what the kernels read (the
    /// system's graph values, the spawn events and their attributes) and dispatches the
    /// initialize kernel for the new particles, then each update kernel.
    ///
    /// The kernels are written for batches of instances of one asset; an effect here is a batch
    /// of one instance, so its buffers hold one instance's sections and the indirection buffers
    /// name instance zero. What scripts observe of a system (how many particles it took and has
    /// alive, whether it sleeps) matches the Unity 6000.0.71f1 Editor (tests/projects/vfx).
    /// </summary>
    internal sealed partial class VFXParticleSystem : VFXSystem
    {
        /// <summary>The thread group size of every kernel the graph compiler writes.</summary>
        const int ThreadsPerGroup = 64;
        /// <summary>The most thread groups one dimension of a dispatch takes.</summary>
        const uint MaxGroupsPerDimension = 0xffff;
        /// <summary>The words that start an instance's graph values: the most particles a kernel
        /// visits, the system's seed, the spawn index of the step's first particle and padding.</summary>
        const int ContextDataWords = 4;
        /// <summary>The dead list starts with the instance's dead count and its copy for the
        /// initialize kernel; the dead particle indices follow.</summary>
        const int DeadListHeaderWords = 2;
        internal readonly uint Capacity;
        internal readonly bool HasKill, HasStrips, ReceivesGpuEvents;

        readonly int m_AttributeBuffer, m_SourceBuffer, m_DeadList, m_Indirection, m_GraphValuesBuffer, m_PrefixSum, m_SpawnBuffer;
        readonly int[] m_GraphValueExpressions, m_GraphValueOffsets;
        readonly int m_BoundsCenter, m_BoundsSize, m_BoundsPadding;
        readonly VFXSpawnerSystem[] m_Spawners;
        readonly Kernel m_Initialize;
        readonly Kernel[] m_Updates;
        /// <summary>The kernels that make outputs' lists of particles to draw for a camera
        /// (frustum culling, sorting by the camera), run for each camera that sees the effect.</summary>
        readonly Kernel[] m_PerCamera;
        /// <summary>The sorts of drawn outputs' lists: after each step's kernels, or after a
        /// camera's.</summary>
        readonly SortTask[] m_StepSorts, m_CameraSorts;
        /// <summary>The sort the system's outputs that share their sort draw (the compiler's
        /// global sort): the kernel that writes each particle's key from the system's list,
        /// then the sort of those keys back into that list; null when no output draws it.</summary>
        readonly Kernel m_GlobalKeys;
        readonly SortTask m_GlobalSort;
        readonly VFXOutput[] m_Outputs;
        /// <summary>The buffers that count the particles of the lists of particles to draw:
        /// those the step's kernels make (emptied before each step) and those the camera's do
        /// (emptied for each camera).</summary>
        readonly int[] m_StepLists, m_CameraLists;
        readonly bool m_HasIndirect;
        /// <summary>The camera (and its view) the per-camera lists were last made for, since the
        /// last step; null: none.</summary>
        Camera m_PreparedCamera;
        Matrix4x4 m_PreparedView, m_PreparedProjection;
        /// <summary>The threads and prefix sum offset of the last step's update kernels.</summary>
        uint m_UpdatedThreads;
        int m_UpdatedPrefix;
        /// <summary>Whether a step uploaded what the outputs' programs read.</summary>
        bool m_Stepped;
        /// <summary>Per source attribute: where an event has it (a word of the event attributes)
        /// and where the kernels read it (a word of an event's structure in the source buffer).</summary>
        readonly (int From, int To, int Structure, int Words)[] m_SourceLayout;

        // The step's spawn events: how many particles each asks for (as prefix sums) and their
        // attributes, in the source buffer's layout.
        readonly List<uint> m_SpawnPrefix = new List<uint>();
        uint[] m_SourceWords = new uint[4];
        uint[] m_SpawnWords = new uint[4];
        readonly uint[] m_GraphWords;
        readonly uint[] m_PrefixWords = new uint[2];
        uint m_Spawned, m_Total;
        uint m_LastActiveFrame;
        bool m_Sleeping = true;

        // The alive count of a system that kills particles is read back from the GPU, when
        // its schedule asks (one the effects of a graph run as a batch share).
        int m_ReadAlive = -1;
        readonly VFXAliveReadback m_Alive;
        /// <summary>Whether the schedule waits for this system's answer, and how many answers
        /// are still to come that it stopped waiting for (asked before the system started
        /// over): answers come in the order they were asked for.</summary>
        bool m_Asked;
        int m_Forgotten;
        /// <summary>The last frame the system was updated in (stepped, or found asleep).</summary>
        uint m_UpdatedFrame;
        Action<AsyncGPUReadbackRequest> m_OnReadback;

        internal VFXParticleSystem(VisualEffect effect, int index, IReadOnlyList<VFXSystem> systems) : base(effect, index)
        {
            var data = effect.Data;
            Capacity = Desc.capacity;
            HasKill = (Desc.flags & VFXSystemFlag.SystemHasKill) != 0;
            HasStrips = (Desc.flags & VFXSystemFlag.SystemHasStrips) != 0;
            ReceivesGpuEvents = (Desc.flags & VFXSystemFlag.SystemReceivedEventGPU) != 0;
            m_AttributeBuffer = Value(Desc.buffers, "attributeBuffer");
            m_SourceBuffer = Value(Desc.buffers, "sourceAttributeBuffer");
            m_DeadList = Value(Desc.buffers, "deadList");
            m_Indirection = Value(Desc.buffers, "instancingIndirectAndActiveIndirect");
            m_GraphValuesBuffer = Value(Desc.buffers, "graphValuesBuffer");
            m_PrefixSum = Value(Desc.buffers, "instancingPrefixSum");
            m_SpawnBuffer = Value(Desc.buffers, "spawnBuffer");
            m_BoundsCenter = Value(Desc.values, "bounds_center");
            m_BoundsSize = Value(Desc.values, "bounds_size");
            m_BoundsPadding = Value(Desc.values, "boundsPadding");

            // The graph values: the system's values from the marker on, in the compiler's order.
            var values = Desc.values ?? Array.Empty<VFXMapping>();
            int marker = Find(values, "graphValuesOffset");
            int first = marker < 0 ? values.Length : values[marker].index;
            m_GraphValueExpressions = new int[Math.Max(0, values.Length - first)];
            for (int i = 0; i < m_GraphValueExpressions.Length; i++) m_GraphValueExpressions[i] = values[first + i].index;
            m_GraphValueOffsets = GraphValueOffsets(data, m_GraphValueExpressions, out int graphWords);
            m_GraphWords = new uint[graphWords];

            m_Spawners = VFXSpawnerSystem.Feeding(Desc.buffers, "spawner_input", systems);
            m_SourceLayout = SourceLayout(data, m_SourceBuffer);

            // The lists of particles to draw: per camera when their name says so (the compiler
            // names a list made for each camera so, which is what an output's
            // `indirectPerCamera` says of the list it draws).
            var stepLists = new List<int>();
            var cameraLists = new List<int>();
            foreach (var mapping in Desc.buffers ?? Array.Empty<VFXMapping>())
                if (mapping.name.StartsWith(IndirectListName, StringComparison.Ordinal))
                    (mapping.name.EndsWith(PerCameraSuffix, StringComparison.Ordinal) ? cameraLists : stepLists).Add(mapping.index);

            var updates = new List<Kernel>();
            var perCamera = new List<Kernel>();
            var sorts = new List<VFXEditorTaskDesc>();
            VFXEditorTaskDesc? globalSort = null;
            ComputeShader globalKeys = null;
            var outputs = new List<VFXOutput>();
            var processors = index < data.Processors.Length ? data.Processors[index] : Array.Empty<UnityEngine.Object>();
            int unsortedList = UnsortedGlobalList(Desc, processors);
            for (int i = 0; i < (Desc.tasks?.Length ?? 0); i++)
            {
                var task = Desc.tasks[i];
                var processor = i < processors.Length ? processors[i] : null;
                if (VFXOutput.IsOutput(task.type))
                {
                    string sourceRefusal = index < data.OutputRefusals.Length && i < data.OutputRefusals[index].Length ? data.OutputRefusals[index][i] : null;
                    string refusal = VFXOutput.Refusal(Desc, task, processor, sourceRefusal);
                    if (refusal == null && unsortedList >= 0 && VFXOutput.Parameter(task, "indirectDraw") != 0 && VFXOutput.Buffer(task, "indirectBuffer") == unsortedList)
                        refusal = GlobalSortNotImported;
                    if (refusal == null) outputs.Add(new VFXOutput(this, task, (Material)processor));
                    else effect.WarnOutputNotDrawn(Desc.name, refusal);
                    continue;
                }
                if (task.type == VFXTaskType.PerOutputSort)
                {
                    sorts.Add(task);
                    continue;
                }
                if (!(processor is ComputeShader shader)) continue;
                if (task.type == VFXTaskType.GlobalSort)
                {
                    globalSort = task;
                    globalKeys = shader;
                    continue;
                }
                if (task.type == VFXTaskType.Initialize) m_Initialize = new Kernel(this, task, shader);
                else if (task.type == VFXTaskType.Update) updates.Add(new Kernel(this, task, shader));
                else if (task.type == VFXTaskType.PerCameraUpdate) perCamera.Add(new Kernel(this, task, shader));
            }
            m_Outputs = outputs.ToArray();
            foreach (var output in m_Outputs) m_HasIndirect |= output.Indirect;
            // Only the per-camera kernels whose list an output draws, and none of the
            // output-update kernels that run at each step for an output that is not drawn: it
            // needs no list made, nor emptied. The update kernel's own list is emptied whether
            // or not it is drawn (the kernel fills it either way).
            m_PerCamera = KeepDrawn(perCamera, false, null);
            m_Updates = KeepDrawn(updates, true, stepLists);
            cameraLists.RemoveAll(list => !Drawn(list));
            m_StepLists = stepLists.ToArray();
            SetUpEvents(systems);
            SetUpStrips();
            SetUpBounds();
            if (HasKill) m_Alive = VFXAliveReadback.Join(this);
            m_CameraLists = cameraLists.ToArray();
            // The update kernel that computes the bounds writes a buffer the compiled graph
            // lists with the system, not with the task.
            if (m_ComputesBounds)
                foreach (var update in m_Updates) update.AlsoBind(BoundsBufferName, m_BoundsBuffer);
            var stepSorts = new List<SortTask>();
            var cameraSorts = new List<SortTask>();
            foreach (var task in sorts)
            {
                var sort = new SortTask(task, Capacity);
                if (sort.Passes == null || !Drawn(sort.List)) continue;
                (sort.PerCamera ? cameraSorts : stepSorts).Add(sort);
            }
            m_StepSorts = stepSorts.ToArray();
            m_CameraSorts = cameraSorts.ToArray();
            if (globalSort.HasValue)
            {
                var sort = SortTask.Global(Desc, globalSort.Value, Capacity);
                if (sort.Passes != null && Drawn(sort.Sorted))
                {
                    m_GlobalSort = sort;
                    m_GlobalKeys = new Kernel(this, globalSort.Value, globalKeys);
                }
            }
        }

        /// <summary>The kernels whose list an output draws, and of those that make no list,
        /// all when <paramref name="unlisted"/>, else those that keep the last frames a drawn
        /// output reads (its motion vectors' temporary buffers); the others are released, and
        /// their lists taken out of <paramref name="lists"/>. A kernel that makes a list and
        /// keeps last frames serves the one output that draws that list, so its list decides
        /// (a kernel kept whose list is not drawn would fill a list nothing empties).</summary>
        Kernel[] KeepDrawn(List<Kernel> kernels, bool unlisted, List<int> lists)
        {
            var kept = new List<Kernel>(kernels.Count);
            foreach (var kernel in kernels)
                if (kernel.List < 0 ? unlisted || FramesDrawn(kernel.Temporary) : Drawn(kernel.List)) kept.Add(kernel);
                else
                {
                    kernel.Release();
                    lists?.Remove(kernel.List);
                }
            return kept.ToArray();
        }

        /// <summary>Whether an output that is drawn reads a temporary buffer of
        /// <paramref name="written"/>'s.</summary>
        bool FramesDrawn(VFXTemporaryBindings written)
        {
            foreach (var output in m_Outputs)
                if (output.Temporary.Shares(written)) return true;
            return false;
        }

        /// <summary>Whether an output draws the list of buffer <paramref name="list"/>.</summary>
        bool Drawn(int list)
        {
            foreach (var output in m_Outputs)
                if (output.Indirect && output.CountBuffer == list) return true;
            return false;
        }

        /// <summary>How the compiler names the system's buffers of lists of particles to draw
        /// (`indirectBuffer0`, `indirectBuffer0_a`, ...), and those it makes for each camera.</summary>
        const string IndirectListName = "indirectBuffer", PerCameraSuffix = "PerCamera";

        /// <summary>How the compiler names a system's buffers of its global sort: the keys, the
        /// scratch list, and the list of particles to draw that the sort orders.</summary>
        internal const string GlobalKeysName = "sortBufferA", GlobalScratchName = "sortBufferB", GlobalListName = "indirectBuffer0";

        /// <summary>A camera's views as the generated programs read them
        /// (`cameraXRSettings`): one view in all, one drawn at once, from the first, as a camera
        /// without XR has (the bits of unsigned integers).</summary>
        internal static readonly int CameraXRSettings = Shader.PropertyToID("cameraXRSettings");
        internal static readonly Vector4 OneView = new Vector4(BitConverter.Int32BitsToSingle(1), BitConverter.Int32BitsToSingle(1), 0f, 0f);

        /// <summary>How an event's attributes map into the source buffer: by name, from the
        /// event attribute layout every spawner shares to the layout the kernels read.</summary>
        static (int, int, int, int)[] SourceLayout(VisualEffectCompiledData data, int sourceBuffer)
        {
            var target = sourceBuffer >= 0 && sourceBuffer < data.GpuBuffers.Length ? data.GpuBuffers[sourceBuffer].layout : null;
            var source = data.CpuBuffers.Length > 0 ? data.CpuBuffers[0].layout : null;
            if (target == null || source == null) return Array.Empty<(int, int, int, int)>();
            var layout = new List<(int, int, int, int)>();
            foreach (var to in target)
                foreach (var from in source)
                    if (from.name == to.name)
                        layout.Add(((int)(from.offset.bucket + from.offset.element), (int)(to.offset.bucket + to.offset.element),
                            (int)to.offset.structure, VFXExpressionHelper.GetSizeOfType(to.type)));
            return layout.ToArray();
        }

        /// <summary>Where each graph value starts in an instance's words, and the words in all:
        /// the context data, then each value in blocks of four words (a value that does not fit
        /// the block starts the next), padded to whole blocks.</summary>
        internal static int[] GraphValueOffsets(VisualEffectCompiledData data, int[] expressions, out int words)
        {
            var offsets = new int[expressions.Length];
            int at = ContextDataWords, block = 0;
            for (int i = 0; i < expressions.Length; i++)
            {
                int size = VFXExpressionHelper.GetSizeOfType(data.ExpressionTypes[expressions[i]]);
                if (block + size > 4) { at += (4 - block % 4) % 4; block = 0; }
                offsets[i] = at;
                at += size;
                block += size;
            }
            words = at + (4 - block % 4) % 4;
            return offsets;
        }

        void PackGraphValues(uint maxParticles, uint seed, uint spawnIndex)
        {
            var data = Effect.Data;
            var words = Effect.Values.Words;
            var into = m_GraphWords;
            into[0] = maxParticles;
            into[1] = seed;
            into[2] = spawnIndex;
            for (int i = 0; i < m_GraphValueExpressions.Length; i++)
            {
                int expression = m_GraphValueExpressions[i];
                var type = data.ExpressionTypes[expression];
                int size = VFXExpressionHelper.GetSizeOfType(type), from = data.ValueOffsets[expression], at = m_GraphValueOffsets[i];
                // A boolean is its low byte.
                for (int k = 0; k < size; k++) into[at + k] = type == VFXValueType.Boolean ? words[from + k] & 0xff : words[from + k];
            }
        }

        // ------------------------------------------------------------------------------ state

        /// <summary>The system's particles as the effect counts them: the particles spawned so
        /// far when none dies, else the count last read back from the GPU (-1 before the first
        /// answer arrives).</summary>
        internal int AliveCount => HasKill ? m_ReadAlive : (int)m_Total;

        internal bool Sleeping => m_Sleeping;

        /// <summary>When the system's alive count is asked for: its own schedule, or the one
        /// its asset's effects share; null for a system that kills no particle.</summary>
        internal VFXAliveReadback AliveSchedule => m_Alive;

        /// <summary>The system's bounds in the effect's space: the box the graph gives it, grown
        /// by its padding. The graph compiler takes the box into the effect's space whatever the
        /// system's (the package's `VFXBasicInitialize.GetOutputSpaceFromSlot` answers `Local`
        /// for it): a system in world space has its box in the effect's space too, as the
        /// Unity 6000.0.71f1 Editor draws and culls it (tests/projects/vfxbounds `manual world`).
        /// False when the graph gives the system no box.</summary>
        internal bool LocalBounds(out Bounds bounds)
        {
            bounds = default;
            // Bounds computed from the particles are in the effect's space already.
            if (m_AutomaticBounds)
            {
                bounds = ComputedBounds;
                return true;
            }
            if (m_BoundsCenter < 0 || m_BoundsSize < 0) return false;
            var values = Effect.Values;
            Vector3 center = values.GetVector(m_BoundsCenter, 3), size = values.GetVector(m_BoundsSize, 3);
            if (m_BoundsPadding >= 0) size += 2f * (Vector3)values.GetVector(m_BoundsPadding, 3);
            bounds = new Bounds(center, size);
            return true;
        }

        internal override void Reset()
        {
            m_SpawnPrefix.Clear();
            m_Spawned = m_Total = 0;
            m_LastActiveFrame = 0;
            m_Sleeping = true;
            m_ReadAlive = -1;
            ForgetAsked();
            ResetBounds();
            m_PrefixWords[0] = m_PrefixWords[1] = 0;
            m_PreparedCamera = null;
            ResetEvents();
            if (Capacity == 0) return;
            ResetStrips();

            // Every particle dead: the list holds the capacity as its count and the indices so
            // that the first particle spawned takes index zero. The attributes start as zeros
            // (no particle alive).
            if (m_DeadList >= 0)
            {
                if (m_NewDeadList == null)
                {
                    m_NewDeadList = new uint[DeadListHeaderWords + Capacity];
                    m_NewDeadList[0] = m_NewDeadList[1] = Capacity;
                    for (uint i = 0; i < Capacity; i++) m_NewDeadList[DeadListHeaderWords + i] = Capacity - i - 1;
                }
                Effect.GpuBuffer(m_DeadList, m_NewDeadList.Length).SetData(m_NewDeadList);
            }
            if (m_AttributeBuffer >= 0)
            {
                var buffer = Effect.GpuBuffer(m_AttributeBuffer, 1);
                buffer.SetData(m_NoAttributes ??= new uint[buffer.count]);
            }
            if (m_Indirection >= 0) Effect.GpuBuffer(m_Indirection, 2).SetData(m_PrefixWords, 0, 0, 2);
        }

        /// <summary>What a reset uploads, made once: a dead list of every particle, and
        /// attributes of none.</summary>
        uint[] m_NewDeadList, m_NoAttributes;

        /// <summary>Takes a spawn event: the whole particles it asks for, as far as the system
        /// has room (a system whose particles never die fills up for good). The events of the
        /// system's spawners are taken at each step; an event wired straight to the system's
        /// Initialize context is taken when the effect processes it, and spawns in the step
        /// that processes it (tests/projects/vfxdirect).</summary>
        internal void TakeEvent(uint[] attributes)
        {
            float asked = attributes.Length > 0 ? BitConverter.UInt32BitsToSingle(attributes[0]) : 0f;
            uint room = Capacity - m_Spawned;
            if (!HasKill) room -= Math.Min(room, m_Total);
            // The count as an unsigned value: a count of minus one or less asks for all the room.
            uint count = Math.Min(VFXExpressionEvaluator.ToUint(asked), room);
            if (count == 0) return;

            int eventIndex = m_SpawnPrefix.Count;
            foreach (var (from, to, structure, size) in m_SourceLayout)
            {
                int at = eventIndex * structure + to;
                if (at + size > m_SourceWords.Length) Array.Resize(ref m_SourceWords, Math.Max(at + size, m_SourceWords.Length * 2));
                Array.Copy(attributes, from, m_SourceWords, at, size);
            }
            m_Spawned += count;
            m_SpawnPrefix.Add((eventIndex == 0 ? 0u : m_SpawnPrefix[eventIndex - 1]) + count);
        }

        void UpdateSleepState(uint frame)
        {
            // A system spawned by GPU events is as active as the system whose kernels spawn
            // into it: what that one's particles spawned this step is counted on the GPU.
            bool spawning = m_Spawned != 0 || ParentAwake;
            if (spawning) m_LastActiveFrame = frame;
            bool wasSleeping = m_Sleeping;
            if (!HasKill) m_Sleeping = m_Total == 0;
            else if (m_LastActiveFrame < m_Alive.AskedFrame)
            {
                // An answer newer than the last spawn says whether anything is left alive; a
                // sleeping system stays asleep until it spawns.
                if (m_Sleeping) return;
                if (!m_Alive.Waiting) m_Sleeping = m_ReadAlive == 0;
            }
            // Without such an answer a system stays as it is, and wakes when it spawns: one
            // that has spawned nothing yet sleeps on (tests/projects/vfx, `draw/over life`:
            // its first count is asked for the frame after its first particle).
            else if (spawning) m_Sleeping = false;
            if (wasSleeping && !m_Sleeping)
            {
                // Awake again: the old count says nothing, and a new one is asked for next frame.
                m_ReadAlive = -1;
                m_Alive?.Woke();
            }
        }

        /// <summary>Whether the kernels of the system compile (checked once, before its first
        /// step): a system with an initialize, update or strip kernel that does not is stopped,
        /// and says so; a per-camera kernel or a global sort's keys kernel that does not is
        /// only left out, and says so. Without a
        /// renderer (a headless run, a test) no kernel runs, nothing is read back and nothing
        /// is said: the system goes on with what it counts itself. Whether there is a renderer
        /// is asked then too, and that answer is final for the system.</summary>
        bool KernelsUsable()
        {
            if (m_KernelsChecked) return m_KernelsUsable;
            m_KernelsChecked = true;
            m_HasRenderer = GraphicsFences.RendererPresent;
            m_KernelsUsable = true;
            if (!m_HasRenderer) return true;
            if (m_Initialize != null) m_KernelsUsable = m_Initialize.Usable();
            m_KernelsUsable &= StripKernelUsable();
            foreach (var update in m_Updates) m_KernelsUsable &= update.Usable();
            // A per-camera kernel (an output's update made for each camera) that does not
            // compile leaves the system simulating, and is not run: what it makes for each
            // camera is not made (Unity 6000.0.71f1: the Editor says the kernel does not
            // compile, counts the particles and draws the output, without motion; vfxlit
            // `moving lines`, whose package kernel of a line output's motion vectors reads a
            // value of the output it does not declare). Measured for that kernel alone: the
            // other kernels of a system still stop it.
            foreach (var kernel in m_PerCamera) kernel.Usable("it is not run: what it makes for each camera is not made");
            // A global sort whose keys kernel does not compile leaves the system simulating: the
            // sort, given no keys, leaves its list empty (Unity 6000.0.71f1: the Editor says the
            // kernel does not compile, counts the particles and draws none of the outputs that
            // share the sort; tests/projects/vfxoutputs `GlobalKeyed`, whose package kernel
            // reads the graph's values it does not declare).
            m_GlobalKeys?.Usable("the outputs that share its sort draw nothing");
            return m_KernelsUsable;
        }

        bool m_KernelsChecked, m_KernelsUsable, m_HasRenderer;

        internal override void Update(VisualEffectState state)
        {
            if (!KernelsUsable()) return;
            m_UpdatedFrame = VFXManager.Frame;
            foreach (var spawner in m_Spawners) TakeEvent(spawner.State.Attribute.Words);
            m_Total += m_Spawned;
            UpdateSleepState(state.FrameIndex);
            if (m_Sleeping || Capacity == 0)
            {
                m_Spawned = 0;
                m_SpawnPrefix.Clear();
                return;
            }

            if (state.LastStep) EmptyBounds();
            uint spawned = m_Spawned;
            uint spawnIndex = m_Total - spawned;
            // A system that neither kills nor takes GPU events visits the particles spawned so
            // far; any other visits its whole capacity.
            uint maxParticles = !HasKill && !ReceivesGpuEvents && !HasStrips ? m_Total : Capacity;
            PackGraphValues(maxParticles, state.Seed, spawnIndex);
            if (m_GraphValuesBuffer >= 0) Effect.GpuBuffer(m_GraphValuesBuffer, m_GraphWords.Length).SetData(m_GraphWords, 0, 0, m_GraphWords.Length);
            m_Stepped = true;

            // The update kernels of a system without a fixed size per instance find their
            // instance in the second prefix sum; the initialize kernel reads the first.
            m_PrefixWords[0] = spawned;
            m_PrefixWords[1] = maxParticles;
            if (m_PrefixSum >= 0) Effect.GpuBuffer(m_PrefixSum, 2).SetData(m_PrefixWords, 0, 0, 2);

            // The step's GPU events start uncounted; the kernels below append them.
            ResetEventCounts();
            if (ReceivesGpuEvents) InitializeFromEvents();
            else if (spawned != 0 && m_Initialize != null)
            {
                int events = m_SpawnPrefix.Count;
                if (events + 1 > m_SpawnWords.Length) Array.Resize(ref m_SpawnWords, Math.Max(events + 1, m_SpawnWords.Length * 2));
                // One active instance: its event count, then each event's particles so far.
                m_SpawnWords[0] = (uint)events;
                for (int i = 0; i < events; i++) m_SpawnWords[1 + i] = m_SpawnPrefix[i];
                if (m_SpawnBuffer >= 0) Effect.GpuBuffer(m_SpawnBuffer, events + 1).SetData(m_SpawnWords, 0, 0, events + 1);
                if (m_SourceBuffer >= 0 && m_SourceLayout.Length > 0)
                {
                    int words = SourceWords(events);
                    Effect.GpuBuffer(m_SourceBuffer, words).SetData(m_SourceWords, 0, 0, words);
                }
                CopyDeadCount();
                m_Initialize.Dispatch(spawned, 0);
            }
            m_Spawned = 0;
            m_SpawnPrefix.Clear();

            bool fixedSize = HasKill || HasStrips;
            uint updated = fixedSize ? Math.Max(AlignThreadGroups(Capacity), ThreadsPerGroup) : maxParticles;
            // The step's lists of particles to draw start empty; the update kernels fill them.
            if (m_HasRenderer)
                foreach (var list in m_StepLists) VFXIndirectArgs.Shared.ResetCount(Effect.GpuBuffer(list, 0));
            m_UpdatedThreads = updated;
            m_UpdatedPrefix = fixedSize ? 0 : 1;
            m_PreparedCamera = null;
            foreach (var update in m_Updates) update.Dispatch(updated, m_UpdatedPrefix);
            UpdateStrips();
            if (m_HasRenderer)
            {
                if (m_GlobalSort != null && !m_GlobalSort.PerCamera) SortGlobally();
                foreach (var sort in m_StepSorts) sort.Run(Effect);
            }
            FillEventArguments();
        }

        /// <summary>Why the outputs that share their system's sort are not drawn when the sort's
        /// kernel was not imported (the Editor always has it, even one that does not compile).</summary>
        internal const string GlobalSortNotImported = "its system's global sort has no kernel (not imported), so the list it draws is not sorted";

        /// <summary>The system's list (`indirectBuffer0`) when the system has a global sort whose
        /// keys kernel was not imported, else -1.</summary>
        static int UnsortedGlobalList(in VFXEditorSystemDesc system, UnityEngine.Object[] processors)
        {
            for (int i = 0; i < (system.tasks?.Length ?? 0); i++)
                if (system.tasks[i].type == VFXTaskType.GlobalSort && !(i < processors.Length && processors[i] is ComputeShader))
                    return VFXSpawnerSystem.Value(system.buffers, GlobalListName);
            return -1;
        }

        /// <summary>The system's global sort: each particle's key written from the system's
        /// list, then sorted back into it (after the step's kernels, or a camera's).</summary>
        void SortGlobally()
        {
            m_GlobalKeys.Dispatch(m_UpdatedThreads, m_UpdatedPrefix);
            m_GlobalSort.Run(Effect);
        }

        /// <summary>The sort of an output's list (a task of the compiled graph): the list of key
        /// and particle pairs an output-update kernel makes, sorted into the indices the output
        /// draws, with a scratch list for a long one.</summary>
        sealed class SortTask
        {
            internal readonly int List, Scratch, Sorted;
            internal readonly bool PerCamera;
            internal readonly VFXSort.Pass[] Passes;
            readonly object m_Capacity;

            internal SortTask(in VFXEditorTaskDesc task, uint capacity)
                : this(VFXOutput.Buffer(task, "srcBuffer"), VFXOutput.Buffer(task, "scratchBuffer"), VFXOutput.Buffer(task, "dstBuffer"),
                    VFXOutput.Parameter(task, "isPerCameraSort") != 0, capacity)
            {
            }

            SortTask(int list, int scratch, int sorted, bool perCamera, uint capacity)
            {
                List = list;
                Scratch = scratch;
                Sorted = sorted;
                PerCamera = perCamera;
                m_Capacity = (int)capacity;
                Passes = List < 0 || Sorted < 0 ? null : VFXSort.Plan(capacity, Scratch >= 0);
            }

            /// <summary>A system's global sort (its task): the keys its kernel writes into the
            /// system's `sortBufferA`, sorted through `sortBufferB` into the system's list of
            /// particles to draw (`indirectBuffer0`), which the outputs that share the sort
            /// draw; for each camera when the task says so.</summary>
            internal static SortTask Global(in VFXEditorSystemDesc system, in VFXEditorTaskDesc task, uint capacity) =>
                new SortTask(VFXSpawnerSystem.Value(system.buffers, GlobalKeysName), VFXSpawnerSystem.Value(system.buffers, GlobalScratchName),
                    VFXSpawnerSystem.Value(system.buffers, GlobalListName), VFXOutput.Parameter(task, "isPerCameraSort") != 0, capacity);

            internal void Run(VisualEffect effect) =>
                VFXSort.Shared.Sort(Passes, m_Capacity, effect.GpuBuffer(List, 0), Scratch >= 0 ? effect.GpuBuffer(Scratch, 0) : null, effect.GpuBuffer(Sorted, 0));
        }

        /// <summary>Before a camera's draws of the system: the lists of particles to draw made
        /// for it (emptied, then filled by the per-camera kernels over the particles the last step
        /// left) and the indirect outputs' arguments computed from them. Done once for a camera
        /// and its view between two steps, however many of the camera's draw lists collect the
        /// effect; another camera between makes them again.</summary>
        internal void PrepareCamera(FrameBuilder.CameraContext camera)
        {
            var eye = camera.Camera;
            if (ReferenceEquals(eye, m_PreparedCamera) && camera.View == m_PreparedView && camera.Projection == m_PreparedProjection) return;
            m_PreparedCamera = eye;
            m_PreparedView = camera.View;
            m_PreparedProjection = camera.Projection;
            foreach (var list in m_CameraLists) VFXIndirectArgs.Shared.ResetCount(Effect.GpuBuffer(list, 0));
            foreach (var kernel in m_PerCamera)
            {
                kernel.SetCamera(camera);
                kernel.Dispatch(m_UpdatedThreads, m_UpdatedPrefix);
            }
            if (m_GlobalSort != null && m_GlobalSort.PerCamera)
            {
                m_GlobalKeys.SetCamera(camera);
                SortGlobally();
            }
            foreach (var sort in m_CameraSorts) sort.Run(Effect);
            foreach (var output in m_Outputs)
                if (output.Indirect) output.FillArguments();
        }

        /// <summary>Before an initialize kernel runs: it takes particles from the dead list as
        /// long as the count the list had when the step began allows, the count's copy.</summary>
        void CopyDeadCount()
        {
            if (HasKill && !HasStrips && m_DeadList >= 0) VFXManager.CopyDeadCount(Effect.GpuBuffer(m_DeadList, 0));
        }

        /// <summary>The particles an output draws: the ones spawned so far of a system that
        /// neither kills nor takes GPU events, else every particle it has room for (the vertex
        /// programs leave out the dead ones). None before the system's first step, nor while
        /// it sleeps (all its particles are dead).</summary>
        internal uint DrawnParticles => !m_Stepped || m_Sleeping ? 0 : !HasKill && !ReceivesGpuEvents && !HasStrips ? Math.Min(m_Total, Capacity) : Capacity;

        /// <summary>Adds the draws of an effect's systems' outputs, by their priority (each
        /// output's `sortPriority`, the lowest first; outputs of equal priority in the order of
        /// their systems, then in each system's own order of outputs): tests/projects/vfxoutputs,
        /// `Priority`, `PriorityTies`.</summary>
        internal static void CollectDraws(VFXParticleSystem[] systems, Renderer renderer, FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            if (systems.Length == 0) return;
            // The order is made once, with the systems (kept by the first of them).
            var order = systems[0].m_EffectOutputs ??= DrawOrder(systems);
            foreach (var system in systems)
                if (system.DrawnParticles != 0 && (system.m_HasIndirect || system.m_PerCamera.Length != 0) && system.m_HasRenderer) system.PrepareCamera(camera);
            foreach (var output in order)
            {
                var system = output.System;
                // Without a renderer (a headless run, a test) no list is made: only direct draws.
                if (system.DrawnParticles != 0 && (!output.Indirect || system.m_HasRenderer)) output.Collect(renderer, camera, into);
            }
        }

        VFXOutput[] m_EffectOutputs;

        static VFXOutput[] DrawOrder(VFXParticleSystem[] systems)
        {
            var outputs = new List<VFXOutput>();
            foreach (var system in systems) outputs.AddRange(system.m_Outputs);
            var order = outputs.ToArray();
            // A stable sort: equal priorities keep the systems' order.
            var keys = new int[order.Length];
            var places = new int[order.Length];
            for (int i = 0; i < order.Length; i++)
            {
                keys[i] = order[i].SortPriority;
                places[i] = i;
            }
            Array.Sort(places, (a, b) => keys[a] != keys[b] ? keys[a].CompareTo(keys[b]) : a.CompareTo(b));
            var sorted = new VFXOutput[order.Length];
            for (int i = 0; i < order.Length; i++) sorted[i] = order[places[i]];
            return sorted;
        }

        /// <summary>The words of the source buffer the step's events reach.</summary>
        int SourceWords(int events)
        {
            int words = 0;
            foreach (var (_, to, structure, size) in m_SourceLayout) words = Math.Max(words, (events - 1) * structure + to + size);
            return Math.Min(words, m_SourceWords.Length);
        }

        /// <summary>Asks the GPU for the alive count of a system that kills particles, when
        /// its schedule does (<see cref="VFXAliveReadback"/>): of a system awake and updated in
        /// <paramref name="frame"/> (an effect culled out of its simulation asks nothing:
        /// tests/projects/vfxoutputs `away`). The count is what the list of dead particles
        /// leaves of the system's room; of strips, the count their kernels keep. False when
        /// nothing was asked.</summary>
        internal bool AskAlive(uint frame)
        {
            int counted = HasStrips ? m_StripData : m_DeadList;
            if (!HasKill || counted < 0 || Capacity == 0 || !m_HasRenderer) return false;
            if (m_Asked || m_Sleeping || m_UpdatedFrame != frame) return false;
            // Asked before the request: its answer may come at once.
            m_Asked = true;
            try
            {
                AsyncGPUReadback.Request(Effect.GpuBuffer(counted, 0), sizeof(uint), 0, m_OnReadback ??= OnReadback);
            }
            catch
            {
                m_Asked = false;
                throw;
            }
            return true;
        }

        void OnReadback(AsyncGPUReadbackRequest request)
        {
            // A system reset since it asked takes no answer from before.
            if (m_Forgotten != 0)
            {
                m_Forgotten--;
                return;
            }
            m_Asked = false;
            if (!request.hasError)
            {
                uint counted = request.GetData<uint>()[0];
                m_ReadAlive = HasStrips ? (int)counted : (int)(Capacity - Math.Min(Capacity, counted));
            }
            m_Alive.Answered();
        }

        /// <summary>An answer asked for is not waited for any more (the system starts over, or
        /// goes).</summary>
        void ForgetAsked()
        {
            if (!m_Asked) return;
            m_Asked = false;
            m_Forgotten++;
            m_Alive.Answered();
        }

        /// <summary>A count rounded up to whole thread groups.</summary>
        static uint AlignThreadGroups(uint count) => (count + ThreadsPerGroup - 1) / ThreadsPerGroup * ThreadsPerGroup;

        /// <summary>The thread groups of a dispatch over <paramref name="count"/> threads: as
        /// many rows as one dimension's limit asks for, each of the same width.</summary>
        static void ThreadGroups(uint count, out int x, out int y)
        {
            uint groups = (count + ThreadsPerGroup - 1) / ThreadsPerGroup;
            uint rows = (groups + MaxGroupsPerDimension - 1) / MaxGroupsPerDimension;
            y = (int)rows;
            x = rows == 0 ? 0 : (int)((groups + rows - 1) / rows);
        }

        /// <summary>The values of a task that are objects: the textures and graphics buffers
        /// its kernel declares, by the names it declares them with (numbers reach a kernel
        /// through the graph values).</summary>
        internal static (int Name, int Expression)[] ObjectValues(VisualEffectCompiledData data, in VFXEditorTaskDesc task)
        {
            var objects = new List<(int, int)>();
            foreach (var value in task.values ?? Array.Empty<VFXMapping>())
            {
                if (value.index < 0 || value.index >= data.ExpressionTypes.Length) continue;
                var type = data.ExpressionTypes[value.index];
                if (VisualEffectCompiledData.IsTextureType(type) || type == VFXValueType.Buffer) objects.Add((Shader.PropertyToID(value.name), value.index));
            }
            return objects.ToArray();
        }

        /// <summary>A compute task of the system: its shader with the buffers it reads bound.</summary>
        sealed class Kernel
        {
            static readonly int s_DispatchWidth = Shader.PropertyToID("dispatchWidth");
            static readonly int s_InstancingConstants = Shader.PropertyToID("instancingConstants");
            static readonly int s_InstancingBufferOffsets = Shader.PropertyToID("instancingBufferOffsets");
            static readonly int s_BakedTexture = Shader.PropertyToID(VFXOutput.BakedTextureName);
            /// <summary>The camera values the generated output-update kernels read for a camera
            /// (its position and its view, as the pipeline sets them for the camera's draws).</summary>
            static readonly int s_WorldSpaceCameraPos = Shader.PropertyToID("_WorldSpaceCameraPos");
            static readonly int s_MatrixV = Shader.PropertyToID("unity_MatrixV");
            /// <summary>The view-projection without jitter the output-update kernels of outputs
            /// with motion vectors place particles' vertices with (URP's
            /// `_NonJitteredViewProjMatrix`): the camera's own, which the still cameras of
            /// tests/projects/vfxoutputs `MovingVectors` cannot tell from another frame's or
            /// camera's (URP sets the global in its motion vectors pass, after the effects'
            /// camera commands: what a moving camera or a second one reads is not
            /// measured).</summary>
            static readonly int s_NonJitteredViewProjection = Shader.PropertyToID("_NonJitteredViewProjMatrix");
            /// <summary>Boxes of the camera values, changed in place for each camera.</summary>
            object m_CameraPosition, m_CameraView, m_CameraViewProjection;
            const string FirstListName = "outputBuffer0";

            readonly VFXParticleSystem m_System;
            readonly VFXEditorTaskDesc m_Task;
            readonly ComputeShader m_Shader;
            readonly int m_Kernel;
            readonly int[] m_BufferNames;
            /// <summary>The buffers bound, to bind one again only once it was replaced.</summary>
            readonly GraphicsBuffer[] m_Bound;
            /// <summary>The textures and graphics buffers the kernel reads: values of the
            /// effect, bound by name (again only once the value is another object).</summary>
            readonly VFXTaskObjects m_Objects;
            readonly VFXTemporaryBindings m_Temporary;
            /// <summary>The camera a per-camera kernel last ran for (its temporary buffers').</summary>
            int m_CameraKey;

            /// <summary>The temporary buffers the kernel writes (an output's last frames).</summary>
            internal VFXTemporaryBindings Temporary => m_Temporary;
            /// <summary>The buffer of the list of particles to draw an output-update kernel
            /// makes (its first, `outputBuffer0`); -1 for another kernel.</summary>
            internal readonly int List = -1;
            int m_DispatchWidth = -1, m_PrefixOffset = -1;
            /// <summary>A buffer of the system's the kernel may declare beyond its task's own
            /// (-1: none).</summary>
            int m_SystemBufferName, m_SystemBuffer = -1;
            GraphicsBuffer m_SystemBufferBound;
            Texture2D m_Baked;
            bool m_Checked, m_Failed;

            internal Kernel(VFXParticleSystem system, in VFXEditorTaskDesc task, ComputeShader shader)
            {
                m_System = system;
                m_Task = task;
                // The task's own copy: its bindings are this effect's.
                m_Shader = UnityEngine.Object.Instantiate(shader);
                m_Kernel = m_Shader.FindKernel("CSMain");
                int count = task.buffers?.Length ?? 0;
                m_BufferNames = new int[count];
                m_Bound = new GraphicsBuffer[count];
                for (int i = 0; i < count; i++)
                {
                    m_BufferNames[i] = Shader.PropertyToID(task.buffers[i].name);
                    if (task.buffers[i].name == FirstListName) List = task.buffers[i].index;
                }
                m_Objects = new VFXTaskObjects(system.Effect.Data, task);
                m_Temporary = new VFXTemporaryBindings(task);
                // One instance, active, in a batch of one, at offset zero: the counts as the
                // kernels read them, the bits of unsigned integers.
                float one = BitConverter.Int32BitsToSingle(1);
                m_Shader.SetVector(s_InstancingConstants, new Vector4(one, one, one, 0f));
                m_Shader.SetVector(CameraXRSettings, OneView);
            }

            /// <summary>Gives the kernel a buffer of its system's under <paramref name="name"/>
            /// as well, unless its task names that buffer itself.</summary>
            internal void AlsoBind(string name, int buffer)
            {
                foreach (var own in m_Task.buffers ?? Array.Empty<VFXMapping>())
                    if (own.name == name) return;
                m_SystemBufferName = Shader.PropertyToID(name);
                m_SystemBuffer = buffer;
            }

            /// <summary>Whether the kernel compiles here; said once when it does not, with what
            /// follows (<paramref name="consequence"/>: by default a system whose kernel cannot
            /// run stops, rather than count particles nothing spawns).</summary>
            internal bool Usable(string consequence = "the system does not simulate")
            {
                if (m_Checked) return !m_Failed;
                m_Checked = true;
                try
                {
                    m_Shader.GetKernelThreadGroupSizes(m_Kernel, out _, out _, out _);
                }
                catch (Exception e)
                {
                    m_Failed = true;
                    var effect = m_System.Effect;
                    Debug.LogError($"Unbound: VisualEffect '{effect.name}': the {m_Task.type} kernel of '{m_System.Desc.name}' does not compile ({e.Message}); {consequence}", effect);
                }
                return !m_Failed;
            }

            /// <summary>Runs the kernel over <paramref name="count"/> threads, the instance's
            /// particle counts at <paramref name="prefixOffset"/> of the prefix sums.</summary>
            internal void Dispatch(uint count, int prefixOffset)
            {
                if (count == 0 || m_Failed) return;
                Bind();
                ThreadGroups(count, out int x, out int y);
                if (x != m_DispatchWidth) m_Shader.SetInt(s_DispatchWidth, m_DispatchWidth = x);
                if (prefixOffset != m_PrefixOffset) m_Shader.SetVector(s_InstancingBufferOffsets, new Vector4(0f, m_PrefixOffset = prefixOffset, 0f, 0f));
                m_Shader.Dispatch(m_Kernel, x, y, 1);
            }

            /// <summary>Runs the kernel over the thread groups that <paramref name="arguments"/>
            /// hold at <paramref name="offset"/> bytes, counted on the GPU (a row of groups:
            /// such a kernel numbers its threads along one dimension).</summary>
            internal void DispatchIndirect(GraphicsBuffer arguments, int offset)
            {
                if (m_Failed) return;
                Bind();
                if (m_PrefixOffset != 0) m_Shader.SetVector(s_InstancingBufferOffsets, new Vector4(0f, m_PrefixOffset = 0, 0f, 0f));
                m_Shader.DispatchIndirect(m_Kernel, arguments, (uint)offset);
            }

            /// <summary>Gives the kernel the textures and buffers it reads, the ones that
            /// changed since it last ran.</summary>
            void Bind()
            {
                var effect = m_System.Effect;
                var values = effect.Values;
                for (int i = 0; i < m_Objects.Slots.Length; i++)
                {
                    if (!m_Objects.Changed(values, i, out object value)) continue;
                    int name = m_Objects.Slots[i].Name;
                    if (value is Texture texture) m_Shader.SetTexture(m_Kernel, name, texture);
                    else if (value is GraphicsBuffer graphicsBuffer) m_Shader.SetBuffer(m_Kernel, name, graphicsBuffer);
                    // A property without an object leaves the kernel what it has without one.
                    else m_Shader.Unbind(m_Kernel, name);
                }
                var baked = effect.BakedTexture;
                if (!ReferenceEquals(baked, m_Baked) && baked != null) m_Shader.SetTexture(m_Kernel, s_BakedTexture, m_Baked = baked);
                for (int i = 0; i < m_BufferNames.Length; i++)
                {
                    int index = m_Task.buffers[i].index;
                    if (index < 0) continue;
                    var buffer = effect.GpuBuffer(index, 0);
                    if (ReferenceEquals(buffer, m_Bound[i])) continue;
                    m_Bound[i] = buffer;
                    m_Shader.SetBuffer(m_Kernel, m_BufferNames[i], buffer);
                }
                for (int i = 0; i < m_Temporary.Count; i++)
                    if (m_Temporary.Changed(effect, m_CameraKey, i, out int name, out var temporary)) m_Shader.SetBuffer(m_Kernel, name, temporary);
                if (m_SystemBuffer < 0) return;
                var ofSystem = effect.GpuBuffer(m_SystemBuffer, 0);
                if (ReferenceEquals(ofSystem, m_SystemBufferBound)) return;
                m_SystemBufferBound = ofSystem;
                m_Shader.SetBuffer(m_Kernel, m_SystemBufferName, ofSystem);
            }

            /// <summary>The camera a per-camera kernel runs for.</summary>
            internal void SetCamera(FrameBuilder.CameraContext camera)
            {
                m_CameraKey = VFXTemporaryBindings.CameraKey(camera.Camera);
                if (m_CameraPosition == null)
                {
                    m_CameraPosition = Vector4.zero;
                    m_CameraView = Matrix4x4.identity;
                    m_CameraViewProjection = Matrix4x4.identity;
                    m_Shader.SetBoxed(s_NonJitteredViewProjection, m_CameraViewProjection);
                    m_Shader.SetBoxed(s_WorldSpaceCameraPos, m_CameraPosition);
                    m_Shader.SetBoxed(s_MatrixV, m_CameraView);
                }
                System.Runtime.CompilerServices.Unsafe.Unbox<Vector4>(m_CameraPosition) = camera.Position;
                System.Runtime.CompilerServices.Unsafe.Unbox<Matrix4x4>(m_CameraView) = camera.View;
                System.Runtime.CompilerServices.Unsafe.Unbox<Matrix4x4>(m_CameraViewProjection) = GL.GetGPUProjectionMatrix(camera.Projection, true) * camera.View;
            }

            internal void Release() => UnityEngine.Object.Destroy(m_Shader);
        }

        internal override void Release()
        {
            ForgetAsked();
            m_Alive?.Leave(this);
            ReleaseEvents();
            ReleaseStrips();
            ReleaseBounds();
            m_Initialize?.Release();
            foreach (var update in m_Updates) update.Release();
            foreach (var kernel in m_PerCamera) kernel.Release();
            m_GlobalKeys?.Release();
            foreach (var output in m_Outputs) output.Release();
        }
    }
}
