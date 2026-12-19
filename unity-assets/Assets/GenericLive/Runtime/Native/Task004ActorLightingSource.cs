#if !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UnityEngine;

namespace TrueLive.All001
{
    // 单人 Forward 重建按原 Light/Gobo Director 求值。原相机逐帧 visibleLights 排序留在收据中待核。
    public sealed class Task004ActorLightingSource
    {
        [Serializable] sealed class StreamInfo { public string file, sha256; public int frames, slotCount, floatsPerSlot; }
        [Serializable] sealed class Lamp { public int sourceLightID, renderingLayers, customLightingType; public float range, spotAngle, innerSpotAngle; }
        [Serializable] sealed class Source { public StreamInfo inputs; public Lamp[] lights; }
        [Serializable] sealed class Manifest { public string schema; public Source partialSource; }
        [Serializable] sealed class Point { public int sourceLightID; public bool headRelative; }
        [Serializable] sealed class Gobo
        {
            public int sourceLightID, customLightingType, sourceCookieID;
            public float range, spotAngle, innerSpotAngle;
            public float[] relativeToHipsXZ, forward, srgb;
        }
        [Serializable] sealed class Additional
        {
            public string schema;
            public StreamInfo inputs, goboInputs;
            public Point[] lights;
            public Gobo[] goboLights;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        struct Register
        {
            [FieldOffset(0)] public Vector4 value;
            [FieldOffset(0)] public uint mask0;
            [FieldOffset(12)] public uint mask3;
        }

        const int SlotCount = 8;
        const int RegisterCount = 1 + 4 * SlotCount;
        const int BufferBytes = RegisterCount * 16;
        const string Keyword = "_ADDITIONAL_ACTOR_LIGHTS";
        static readonly int BufferId = Shader.PropertyToID("ShaderVariablesActorLighting");
        static readonly int IndexId = Shader.PropertyToID("_ActorIndex");
        readonly Register[] registers = new Register[RegisterCount];
        readonly Plane[] frustum = new Plane[6];
        readonly List<int> selected = new List<int>(SlotCount);
        Source source;
        Transform head;
        Transform hips;
        float[] samples;
        float[] pointSamples, goboIntensity;
        Additional additional;
        LiveContext context;
        ComputeBuffer buffer;

        public void Initialize(LiveContext ctx)
        {
            Cleanup();
            context = ctx;
            var path = Path.Combine(ctx.RootDir, "manifest", "task004-r2-actor-lighting.json");
            var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(path));
            if (manifest == null || manifest.schema != "task004-r2-actor-lighting/1")
                throw new InvalidDataException("角色灯数据版本错误");
            source = manifest.partialSource;
            var stream = source.inputs;
            if (stream.frames != ctx.TotalFrames || stream.slotCount <= 0 || stream.floatsPerSlot != 7 ||
                source.lights == null || source.lights.Length != stream.slotCount ||
                source.lights.Any(l => (l.renderingLayers & 4) == 0 || l.customLightingType != 0 ||
                                      l.range <= 0 || l.innerSpotAngle <= 0 || l.spotAngle < l.innerSpotAngle))
                throw new InvalidDataException("角色灯 Timeline 源数据布局错误");
            samples = LoadFloats(ctx.RootDir, stream);
            string otherPath = Path.Combine(ctx.RootDir, "manifest", "task004-r2-point-lighting.json");
            additional = JsonUtility.FromJson<Additional>(File.ReadAllText(otherPath));
            if (additional == null || additional.schema != "task004-r2-point-lighting/1" ||
                additional.inputs.slotCount <= 0 || additional.inputs.floatsPerSlot != 8 ||
                additional.inputs.frames != stream.frames || additional.lights.Length != additional.inputs.slotCount ||
                additional.goboInputs.slotCount < 0 || additional.goboInputs.floatsPerSlot != 1 ||
                additional.goboInputs.frames != stream.frames || additional.goboLights.Length != additional.goboInputs.slotCount ||
                additional.goboLights.Any(l => l.customLightingType != 1 || l.sourceCookieID <= 0 ||
                                               l.forward.Length != 3 || l.relativeToHipsXZ.Length != 3 || l.srgb.Length != 3))
                throw new InvalidDataException("角色点灯或 Gobo 源数据布局错误");
            pointSamples = LoadFloats(ctx.RootDir, additional.inputs);
            goboIntensity = LoadFloats(ctx.RootDir, additional.goboInputs);
            head = ctx.Rig?.Nodes?.SingleOrDefault(n => n && n.name == "Head");
            hips = ctx.Rig?.Nodes?.SingleOrDefault(n => n && n.name == "Hips" && n.parent && n.parent.name == "Reference");
            ctx.ModuleMetrics["M2.actorLightingSource"] = $"APPROX_TEMP Forward: {stream.slotCount} spots + {additional.inputs.slotCount} points + {additional.goboInputs.slotCount} Gobo, reconstructed cull";
#if !UNITY_EDITOR
            buffer = StudioBufferOwners.Record(new ComputeBuffer(RegisterCount, 16, ComputeBufferType.Constant));
#else
            buffer = new ComputeBuffer(RegisterCount, 16, ComputeBufferType.Constant);
#endif
        }

        static float[] LoadFloats(string root, StreamInfo stream)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root, stream.file));
            using (var hash = SHA256.Create())
            {
                string actual = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
                if (!BitConverter.IsLittleEndian || bytes.Length != stream.frames*stream.slotCount*stream.floatsPerSlot*4 ||
                    !string.Equals(actual, stream.sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("角色灯 Timeline 数据哈希或长度不符");
            }
            var floats = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
            return floats;
        }

        public void ApplyFrame(int frame, IEnumerable<Material> actorMaterials)
        {
            Shader.DisableKeyword(Keyword);
            if (source == null || buffer == null) return;
            Array.Clear(registers, 0, registers.Length);
            selected.Clear();
            int slot = 0;
            if (frame >= 0 && frame < source.inputs.frames && head && context.MainCamera &&
                TryActorBounds(out var bounds))
            {
                Vector3 target = head.position + Vector3.up * 0.2f;
                GeometryUtility.CalculateFrustumPlanes(context.MainCamera, frustum);
                for (int i = 0; i < source.lights.Length; i++)
                {
                    int start = (frame * source.inputs.slotCount + i) * source.inputs.floatsPerSlot;
                    var light = source.lights[i];
                    var position = new Vector3(samples[start], samples[start+1], samples[start+2]);
                    var forward = (target - position).normalized;
                    float intensity = samples[start+6];
                    if (intensity <= 0f || forward == Vector3.zero || !MayIntersectFrustum(position, forward, light.range, light.spotAngle))
                        continue;
                    var color = new Color(samples[start+3], samples[start+4], samples[start+5], 1f);
                    WriteSlot(ref slot, light.sourceLightID, bounds, position, color, intensity, light.range, -forward,
                              light.customLightingType, light.spotAngle, light.innerSpotAngle);
                }
                AddPoints(frame, bounds, ref slot);
                if (hips) AddGobos(frame, bounds, ref slot);
            }
            // 保留索引 15 的全可见灯字节。单人重建演员分配到索引 0。
            registers[0].mask3 = ((1u << slot) - 1u) << 24;
            buffer.SetData(registers);
            Shader.SetGlobalConstantBuffer(BufferId, buffer, 0, BufferBytes);
            if (registers[0].mask0 != 0u) Shader.EnableKeyword(Keyword);
            foreach (var material in actorMaterials)
                if (material && material.HasProperty(IndexId)) material.SetFloat(IndexId, 0f);
            if (frame == 15 || frame == 555 || frame == 2100 || frame == 2375)
            {
                string detail = "APPROX_TEMP Forward source, reconstructed cull; mask=" + registers[0].mask0 +
                                ", visible=" + slot + ", selected source IDs=" + string.Join(",", selected);
                context.ModuleMetrics["M2.actorLighting." + frame] = detail;
                Debug.Log("[M2] actor lighting f" + frame + " " + detail);
            }
        }

        void AddPoints(int frame, Bounds bounds, ref int slot)
        {
            var stream = additional.inputs;
            for (int i=0; i<stream.slotCount; i++)
            {
                int start = (frame * stream.slotCount + i) * stream.floatsPerSlot;
                float intensity = pointSamples[start+6];
                if (intensity <= 0f) continue;
                var light = additional.lights[i];
                Vector3 pos = new Vector3(pointSamples[start], pointSamples[start+1], pointSamples[start+2]);
                if (light.headRelative) pos += head.position;
                float range = pointSamples[start+7];
                bool visible = true;
                foreach (var plane in frustum)
                    if (plane.GetDistanceToPoint(pos) < -range) { visible=false; break; }
                if (!visible) continue;
                var color = new Color(pointSamples[start+3],pointSamples[start+4],pointSamples[start+5],1f);
                WriteSlot(ref slot, light.sourceLightID, bounds, pos, color, intensity, range, Vector3.forward, 0, 0f, 0f);
            }
        }

        void AddGobos(int frame, Bounds bounds, ref int slot)
        {
            Vector3 anchor = hips.position;
            anchor.y = 0f;
            for (int i=0; i<additional.goboLights.Length; i++)
            {
                float intensity = goboIntensity[frame * additional.goboLights.Length + i];
                if (intensity <= 0f) continue;
                var light = additional.goboLights[i];
                var p = light.relativeToHipsXZ;
                var f = light.forward;
                var c = light.srgb;
                Vector3 pos = anchor + new Vector3(p[0],p[1],p[2]);
                Vector3 forward = new Vector3(f[0],f[1],f[2]);
                if (!MayIntersectFrustum(pos, forward, light.range, light.spotAngle)) continue;
                WriteSlot(ref slot, light.sourceLightID, bounds, pos, new Color(c[0],c[1],c[2],1f), intensity,
                          light.range, -forward, light.customLightingType, light.spotAngle, light.innerSpotAngle);
            }
        }

        void WriteSlot(ref int slot, int sourceId, Bounds bounds, Vector3 pos, Color srgb, float intensity,
                       float range, Vector3 direction, int type, float spotAngle, float innerAngle)
        {
            if (slot >= SlotCount) throw new InvalidDataException("源候选超过八槽，需要原相机的可见灯排序");
            var color = srgb.linear;
            registers[1+slot].value = new Vector4(pos.x,pos.y,pos.z,1f);
            // 本实现使用无 cookie 的原 Forward 变体。源纹理的 PathID 不等于运行时 atlas 下标。
            registers[9+slot].value = new Vector4(color.r*intensity,color.g*intensity,color.b*intensity,-1f);
            registers[17+slot].value = Attenuation(range,spotAngle,innerAngle);
            registers[25+slot].value = new Vector4(direction.x,direction.y,direction.z,type);
            if (bounds.SqrDistance(pos) <= range*range)
            {
                registers[0].mask0 |= 1u << slot;
                selected.Add(sourceId);
            }
            slot++;
        }

        bool TryActorBounds(out Bounds bounds)
        {
            bounds = default;
            bool exists = false;
            if (context.ActorRenderers == null) return false;
            foreach (var renderer in context.ActorRenderers)
            {
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (exists) bounds.Encapsulate(renderer.bounds);
                else bounds = renderer.bounds;
                exists = true;
            }
            return exists;
        }

        // 源灯锥对六个平面作保守测试。原相机 CullingResults 的灯序仍缺同帧记录。
        bool MayIntersectFrustum(Vector3 apex, Vector3 forward, float range, float angle)
        {
            Vector3 end = apex + forward * range;
            float radius = range * Mathf.Tan(angle * (Mathf.Deg2Rad * 0.5f));
            foreach (var plane in frustum)
            {
                float cosine = Vector3.Dot(plane.normal, forward);
                float radial = radius * Mathf.Sqrt(Mathf.Max(0f, 1f - cosine*cosine));
                if (plane.GetDistanceToPoint(apex) < 0f && plane.GetDistanceToPoint(end) + radial < 0f)
                    return false;
            }
            return true;
        }

        static Vector4 Attenuation(float range, float spotAngle, float innerAngle)
        {
            float squared = range * range;
            float fade = 0.8f * 0.8f * squared - squared;
            if (spotAngle == 0f) return new Vector4(1f / Mathf.Max(0.0001f,squared), -squared / fade, 0f, 1f);
            float outer = Mathf.Cos(Mathf.Deg2Rad * spotAngle * 0.5f);
            float inner = Mathf.Cos(Mathf.Deg2Rad * innerAngle * 0.5f);
            float scale = 1f / Mathf.Max(0.001f, inner - outer);
            return new Vector4(1f / Mathf.Max(0.0001f, squared), -squared / fade, scale, -outer * scale);
        }

        public void Cleanup()
        {
            Shader.DisableKeyword(Keyword);
            if (buffer != null)
            {
                Shader.SetGlobalConstantBuffer(BufferId, (ComputeBuffer)null, 0, 0);
                buffer.Release();
                buffer = null;
            }
            source = null;
            samples = null;
            additional = null;
            pointSamples = null;
            goboIntensity = null;
            head = null;
            hips = null;
            context = null;
        }
    }
}
#endif
