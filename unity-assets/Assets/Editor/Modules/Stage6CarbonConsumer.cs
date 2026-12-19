// =============================================================================
// Stage6CarbonConsumer · 7,142 席暗场剪影 + 170 BPM 双手 GPU Instancing 荧光棒
// -----------------------------------------------------------------------------
// 严格按 DSH-STAGE6-CARBON-SPEC.md §三 紧凑二进制 ABI 消费：
//   静态：seats-static-7142.f32 (4x4 行主序世界矩阵), seats-meta-7142.bin,
//         penlight-mslots-6x16.f32 (6 组列主序局部握持矩阵)
//   动态：10 分片 × 466 帧，每帧 15,460 B：
//         [0..24]  If3fI (frame, seconds, lookAt XYZ, frameFlags)
//         [24..120] float32[8][3] 色表
//         [120..1144] float32[16][16] 8 lane × 2 手 4x4 行主序握持矩阵
//         [1144..1176] float32[8] lane 相位
//         [1176..8318] uint8[7142] 每席色槽
//         [8318..15460] uint8[7142] 每席有效开关
// 每席荧光棒数 countCode 0..2 → 1..3；手型 1=Default/2=Cutout。
// 8 槽色表 palette8[i] = authorColor[i % 3]（3→8 槽 EXACT_ORIGINAL 规则）。
// 只读分片；默认全关（GAKUMAS_STAGE6_MODE!=carbon 时不实例化）。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TrueLive.All001
{
    sealed class Stage6CarbonConsumer : IDisposable
    {
        public static bool Enabled => Environment.GetEnvironmentVariable("GAKUMAS_STAGE6_MODE") == "carbon";

        [Serializable] sealed class Shard { public string file; public int first, last, frameRecordBytes; }
        [Serializable] sealed class Catalog { public int seatCount, frames, frameRecordBytes; public Shard[] orderedShards; }
        readonly Catalog catalog;
        readonly int SEAT_COUNT = 7142;
        readonly int FRAME_BYTES = 15460;
        const int SHARD_FRAMES = 466;

        // ---- 每席元数据（seats-meta-7142.bin 16 B） ----
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct SeatMeta
        {
            public float quantizedIntensity;
            public byte phaseLane;
            public byte bodySubmesh;
            public byte hand0Type;
            public byte hand1Type;
            public byte countCode;      // 0..2 -> 1..3 支
            public byte colorOffset;
            public ushort octreeCell;
            public uint rawFlags;
        }

        // ---- 每帧头 24 B ----
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct FrameHeader
        {
            public int frame;
            public float seconds;
            public float lookAtX, lookAtY, lookAtZ;
            public uint frameFlags;
        }

        // ---- per-instance GPU buffer 元素 ----
        [StructLayout(LayoutKind.Sequential)]
        struct CrowdInstance
        {
            public Matrix4x4 objectToWorld;   // 64 B
            public Vector4 color;             // 16 B
        }

        readonly LiveContext ctx;
        readonly string directory;
        readonly Matrix4x4[] seatStatic;
        readonly SeatMeta[] seatMeta;
        readonly Matrix4x4[] mslots = new Matrix4x4[6];
        readonly Vector4[] palette8 = new Vector4[8];
        readonly Matrix4x4[] handMats = new Matrix4x4[16];
        readonly float[] lanePhase = new float[8];
        readonly byte[] seatColorSlot;
        readonly byte[] seatOn;
        readonly Batch[] bodies = new Batch[8];
        readonly Batch[] sticks = new Batch[2];
        readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>();
        readonly CrowdPass pass;
        FrameHeader header;
        public int InstanceCount => sticks[0].count + sticks[1].count;
        public int SeatCount => SEAT_COUNT;

        // CommandBuffer submissions are camera-local, even for multiple manual renders
        // in one Editor tick. There is no proxy MeshRenderer with origin-only bounds.
        sealed class Batch : IDisposable
        {
            public readonly CrowdInstance[] instances;
            public int count;
            readonly GraphicsBuffer buffer;
            readonly Material material;
            readonly Mesh mesh;
            readonly int submesh;

            public Batch(Mesh mesh, int submesh, Shader shader, Texture2D map, int kind, int capacity)
            {
                this.mesh = mesh;
                this.submesh = submesh;
                instances = new CrowdInstance[capacity];
                buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, Marshal.SizeOf<CrowdInstance>());
                material = new Material(shader) { name = "Stage6_" + mesh.name + "_" + submesh, enableInstancing = true };
                material.SetBuffer("_Instances", buffer);
                material.SetFloat("_Kind", kind);
                material.SetTexture("_BaseMap", map);
            }

            public void Upload()
            {
                if (count > 0) buffer.SetData(instances, 0, 0, count);
            }

            public void Draw(CommandBuffer cmd)
            {
                if (count > 0) cmd.DrawMeshInstancedProcedural(mesh, submesh, material, 0, count);
            }

            public void Dispose()
            {
                buffer.Dispose();
                UnityEngine.Object.DestroyImmediate(material);
            }
        }

        sealed class CrowdPass : ScriptableRenderPass
        {
            readonly Stage6CarbonConsumer owner;
            readonly bool drawBodies = Environment.GetEnvironmentVariable("C8_ARM") != "bodyOff";

            public CrowdPass(Stage6CarbonConsumer owner)
            {
                this.owner = owner;
                renderPassEvent = RenderPassEvent.AfterRenderingOpaques;
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                var cmd = CommandBufferPool.Get("Stage6 crowd and penlights");
                try
                {
                    if (drawBodies)
                        foreach (var batch in owner.bodies) batch.Draw(cmd);
                    foreach (var batch in owner.sticks) batch.Draw(cmd);
                    if(owner.ctx.ModuleMetrics.TryGetValue("LiveConsole",out var control) && control is LiveConsoleEffects preview)
                        preview.DrewCrowd=true;
                    context.ExecuteCommandBuffer(cmd);
                }
                finally { CommandBufferPool.Release(cmd); }
            }
        }

        readonly System.Diagnostics.Stopwatch renderTimer = new System.Diagnostics.Stopwatch();

        void EndRender(ScriptableRenderContext context, Camera camera)
        {
            if (!GenericDeferredFeature.IsView(camera,ctx.MainCamera)) return;
            if(!renderTimer.IsRunning) return;
            renderTimer.Stop();
            Debug.Log(FormattableString.Invariant($"[C8-render] frame={header.frame} ms={renderTimer.Elapsed.TotalMilliseconds:F3}"));
        }

        void Enqueue(ScriptableRenderContext context, Camera camera)
        {
            if (!GenericDeferredFeature.IsView(camera,ctx.MainCamera)) return;
            if(ctx.ModuleMetrics.TryGetValue("LiveConsole",out var control) && control is LiveConsoleEffects preview)
            {
                if(!preview.Crowd) return;
                // 只对新视点重建按距离分带的实例，不读分片、不重新求值轨道。
                if(instanceEye!=camera.transform.position) BuildInstanceData();
            }
            renderTimer.Restart();
            camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(pass);
        }

        [Serializable] sealed class MapSlot
        {
            public string name, sha256;
            public int width, height, format, mips, space, length;
        }
        [Serializable] sealed class MapCatalog { public MapSlot[] crowdMeshData, penlightMeshData; }

        // The order is the source subMesh material order, including repeated PPtrs.
        Texture2D SourceMap(MapSlot slot)
        {
            if (string.IsNullOrEmpty(slot.name)) return Texture2D.whiteTexture;
            if (slot.name != Path.GetFileName(slot.name) || slot.width <= 0 || slot.height <= 0 ||
                slot.mips <= 0 || (slot.format != (int)TextureFormat.BC7 && slot.format != (int)TextureFormat.BC6H))
                throw new InvalidDataException("Invalid crowd texture " + slot.name);
            if (textures.TryGetValue(slot.sha256, out var previous)) return previous;
            var raw = File.ReadAllBytes(Path.Combine(LiveSongConfig.Current.crowdTextures, slot.name + ".bin"));
            using (var hash = System.Security.Cryptography.SHA256.Create())
                if (raw.Length != slot.length || !string.Equals(BitConverter.ToString(hash.ComputeHash(raw)).Replace("-", ""),
                    slot.sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Crowd texture mismatch " + slot.name);
            var texture = new Texture2D(slot.width, slot.height, (TextureFormat)slot.format, slot.mips, slot.space == 0) { name = slot.name };
            textures.Add(slot.sha256, texture);
            texture.LoadRawTextureData(raw);
            texture.Apply(false, true);
            return texture;
        }

        // These are the original streamed BC7 mip chains, extracted from crw_mdl_mix.
        // The model's submesh material pointers repeat 02 and 05.
        Texture2D Texture(string name, int size)
        {
            if (textures.TryGetValue(name, out var existing)) return existing;
            var path = Path.Combine(ctx.RootDir, "..", "render-out", "codex_rebuild", "run-001",
                                    "C8-work", "textures", name + ".bin");
            var bytes = File.ReadAllBytes(path);
            var texture = new Texture2D(size, size, TextureFormat.BC7, true, false) { name = name };
            textures.Add(name, texture);
            texture.LoadRawTextureData(bytes);
            texture.Apply(false, true);
            return texture;
        }

        public Stage6CarbonConsumer(LiveContext context, Mesh crowd, Mesh penlight)
        {
            ctx = context;
            directory = LiveSongConfig.Enabled ? LiveSongConfig.Current.crowdPath : Environment.GetEnvironmentVariable("GAKUMAS_STAGE6_DIR");
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                throw new DirectoryNotFoundException("GAKUMAS_STAGE6_DIR");
            if (crowd.subMeshCount != 8 || penlight.subMeshCount != 2 ||
                penlight.GetIndexCount(0) != 30 || penlight.GetIndexCount(1) != 6)
                throw new InvalidDataException("Unexpected Stage6 meshes");
            var shader = Shader.Find("Gakumas/M7Stage6Penlight");
            if (!shader || !shader.isSupported) throw new InvalidOperationException("Stage6 shader missing");
            if (LiveSongConfig.Enabled)
            {
                catalog=JsonUtility.FromJson<Catalog>(File.ReadAllText(Path.Combine(directory,"aggregate.json")));
                SEAT_COUNT=catalog.seatCount;
                FRAME_BYTES=catalog.frameRecordBytes;
                if(SEAT_COUNT<=0 || FRAME_BYTES!=1176+2*SEAT_COUNT || catalog.frames!=ctx.TotalFrames ||
                   catalog.orderedShards==null) throw new InvalidDataException("Stage6 record layout");
            }
            seatStatic=new Matrix4x4[SEAT_COUNT];seatMeta=new SeatMeta[SEAT_COUNT];
            seatColorSlot=new byte[SEAT_COUNT];seatOn=new byte[SEAT_COUNT];record=new byte[FRAME_BYTES];
            LoadStatic();
            var counts = new int[8];
            var capacity = new int[2];
            var bounds = new Bounds(seatStatic[0].GetColumn(3), Vector3.zero);
            for (int i = 0; i < SEAT_COUNT; i++)
            {
                var meta = seatMeta[i];
                if (meta.bodySubmesh != ((meta.rawFlags >> 20) & 7) || meta.phaseLane > 7 ||
                    meta.hand0Type < 1 || meta.hand0Type > 2 || meta.hand1Type < 1 || meta.hand1Type > 2 ||
                    meta.countCode > 2 || seatStatic[i].GetRow(3) != new Vector4(0, 0, 0, 1))
                    throw new InvalidDataException("Stage6 seat record " + i);
                counts[meta.bodySubmesh]++;
                capacity[meta.hand0Type - 1] += meta.countCode + 1;
                capacity[meta.hand1Type - 1] += meta.countCode + 1;
                bounds.Encapsulate((Vector3)seatStatic[i].GetColumn(3));
            }
            Debug.Log("[C8] seat bounds " + bounds + " submeshes=" + string.Join(",", counts)
                + " crowd=" + crowd.bounds + " penlight=" + penlight.bounds);
            try
            {
                if (LiveSongConfig.Enabled)
                {
                    var file = Path.Combine(LiveSongConfig.Current.crowdTextures, "textures.json");
                    var sources = JsonUtility.FromJson<MapCatalog>(File.ReadAllText(file));
                    if (sources?.crowdMeshData?.Length != bodies.Length || sources.penlightMeshData?.Length != sticks.Length)
                        throw new InvalidDataException(file);
                    for (int i = 0; i < bodies.Length; i++)
                        bodies[i] = new Batch(crowd, i, shader, SourceMap(sources.crowdMeshData[i]), 0, counts[i]);
                    for (int i = 0; i < sticks.Length; i++)
                        sticks[i] = new Batch(penlight, i, shader, SourceMap(sources.penlightMeshData[i]), i + 1, capacity[i]);
                }
                else
                {
                int[] maps = { 0, 1, 2, 2, 4, 5, 5, 7 };
                for (int i = 0; i < bodies.Length; i++)
                {
                    int id = maps[i];
                    var map = Texture("t_crw_audience-0" + id + "-low", id == 4 || id == 7 ? 1024 : 512);
                    bodies[i] = new Batch(crowd, i, shader, map, 0, counts[i]);
                }
                sticks[0] = new Batch(penlight, 0, shader, Texture2D.whiteTexture, 1, capacity[0]);
                sticks[1] = new Batch(penlight, 1, shader, Texture("t_crw_penlight-02", 256), 2, capacity[1]);
                }
                pass = new CrowdPass(this);
                RenderPipelineManager.beginCameraRendering += Enqueue;
                RenderPipelineManager.endCameraRendering += EndRender;
            }
            catch { Dispose(); throw; }
        }


        void LoadStatic()
        {
            var seatsPath = Path.Combine(directory, "seats-static-"+SEAT_COUNT+".f32");
            var metaPath = Path.Combine(directory, "seats-meta-"+SEAT_COUNT+".bin");
            var mslotPath = Path.Combine(directory, "penlight-mslots-6x16.f32");

            var seatsBytes = File.ReadAllBytes(seatsPath);
            var metaBytes = File.ReadAllBytes(metaPath);
            var mslotBytes = File.ReadAllBytes(mslotPath);
            if (seatsBytes.Length != SEAT_COUNT * 16 * 4) throw new InvalidDataException("Stage6 seats static size");
            if (metaBytes.Length != SEAT_COUNT * 16) throw new InvalidDataException("Stage6 seats meta size");
            if (mslotBytes.Length != 6 * 16 * 4) throw new InvalidDataException("Stage6 mslot size");

            for (int i = 0; i < SEAT_COUNT; i++)
            {
                var cols = new Vector4[4];
                for (int c = 0; c < 4; c++)
                    cols[c] = new Vector4(
                        BitConverter.ToSingle(seatsBytes, (i * 16 + c * 4 + 0) * 4),
                        BitConverter.ToSingle(seatsBytes, (i * 16 + c * 4 + 1) * 4),
                        BitConverter.ToSingle(seatsBytes, (i * 16 + c * 4 + 2) * 4),
                        BitConverter.ToSingle(seatsBytes, (i * 16 + c * 4 + 3) * 4));
                seatStatic[i] = new Matrix4x4(cols[0], cols[1], cols[2], cols[3]).transpose;
            }

            for (int i = 0; i < SEAT_COUNT; i++)
            {
                seatMeta[i] = new SeatMeta
                {
                    quantizedIntensity = BitConverter.ToSingle(metaBytes, i * 16),
                    phaseLane = metaBytes[i * 16 + 4],
                    bodySubmesh = metaBytes[i * 16 + 5],
                    hand0Type = metaBytes[i * 16 + 6],
                    hand1Type = metaBytes[i * 16 + 7],
                    countCode = metaBytes[i * 16 + 8],
                    colorOffset = metaBytes[i * 16 + 9],
                    octreeCell = BitConverter.ToUInt16(metaBytes, i * 16 + 10),
                    rawFlags = BitConverter.ToUInt32(metaBytes, i * 16 + 12),
                };
            }

            for (int m = 0; m < 6; m++)
            {
                var cols = new Vector4[4];
                for (int c = 0; c < 4; c++)
                    cols[c] = new Vector4(
                        BitConverter.ToSingle(mslotBytes, (m * 16 + c * 4 + 0) * 4),
                        BitConverter.ToSingle(mslotBytes, (m * 16 + c * 4 + 1) * 4),
                        BitConverter.ToSingle(mslotBytes, (m * 16 + c * 4 + 2) * 4),
                        BitConverter.ToSingle(mslotBytes, (m * 16 + c * 4 + 3) * 4));
                mslots[m] = new Matrix4x4(cols[0], cols[1], cols[2], cols[3]);
            }

        }

        readonly byte[] record;

        byte[] ReadFrame(int frame)
        {
            int first;
            string path;
            if (catalog!=null)
            {
                var chunk=Array.Find(catalog.orderedShards, s=>frame>=s.first && frame<=s.last);
                if(chunk==null || chunk.frameRecordBytes!=FRAME_BYTES || Path.GetFileName(chunk.file)!=chunk.file)
                    throw new InvalidDataException("Stage6 shard "+frame);
                first=chunk.first;
                path=Path.Combine(directory,chunk.file);
            }
            else
            {
                int i=frame/SHARD_FRAMES;
                first=i*SHARD_FRAMES;
                path=Path.Combine(directory,string.Format(CultureInfo.InvariantCulture,
                    "shard-{0:D2}-{1:D4}-{2:D4}.bin",i,first,first+SHARD_FRAMES-1));
            }
            using (var stream = File.OpenRead(path))
            {
                stream.Position = (frame - first) * FRAME_BYTES;
                int offset = 0;
                while (offset < record.Length)
                {
                    int read = stream.Read(record, offset, record.Length - offset);
                    if (read == 0) throw new EndOfStreamException(path);
                    offset += read;
                }
            }
            return record;
        }

        public void Apply(int frame)
        {
            var b = ReadFrame(frame);

            header = new FrameHeader
            {
                frame = BitConverter.ToInt32(b, 0),
                seconds = BitConverter.ToSingle(b, 4),
                lookAtX = BitConverter.ToSingle(b, 8),
                lookAtY = BitConverter.ToSingle(b, 12),
                lookAtZ = BitConverter.ToSingle(b, 16),
                frameFlags = BitConverter.ToUInt32(b, 20),
            };
            if (header.frame != frame) throw new InvalidDataException("Stage6 frame header mismatch: " + frame);

            // 色表 [24..120] float32[8][3]
            for (int k = 0; k < 8; k++)
            {
                float r = BitConverter.ToSingle(b, 24 + k * 12 + 0);
                float g = BitConverter.ToSingle(b, 24 + k * 12 + 4);
                float bl = BitConverter.ToSingle(b, 24 + k * 12 + 8);
                palette8[k] = new Vector4(r, g, bl, 1f);
            }

            // 握持矩阵 [120..1144] float32[16][16]（行主序 4x4）
            for (int m = 0; m < 16; m++)
            {
                var rows = new Vector4[4];
                for (int r = 0; r < 4; r++)
                    rows[r] = new Vector4(
                        BitConverter.ToSingle(b, 120 + (m * 16 + r * 4 + 0) * 4),
                        BitConverter.ToSingle(b, 120 + (m * 16 + r * 4 + 1) * 4),
                        BitConverter.ToSingle(b, 120 + (m * 16 + r * 4 + 2) * 4),
                        BitConverter.ToSingle(b, 120 + (m * 16 + r * 4 + 3) * 4));
                // Matrix4x4(Vector4 col0,col1,col2,col3) 期望列；行主序数据转列
                handMats[m] = new Matrix4x4(
                    new Vector4(rows[0].x, rows[1].x, rows[2].x, rows[3].x),
                    new Vector4(rows[0].y, rows[1].y, rows[2].y, rows[3].y),
                    new Vector4(rows[0].z, rows[1].z, rows[2].z, rows[3].z),
                    new Vector4(rows[0].w, rows[1].w, rows[2].w, rows[3].w));
            }

            // lane 相位 [1144..1176]
            for (int k = 0; k < 8; k++)
                lanePhase[k] = BitConverter.ToSingle(b, 1144 + k * 4);

            // 色槽 [1176..8318]
            Array.Copy(b, 1176, seatColorSlot, 0, SEAT_COUNT);
            // 开关 [8318..15460]
            Array.Copy(b, 1176 + SEAT_COUNT, seatOn, 0, SEAT_COUNT);

            BuildInstanceData();
        }


        Vector3 instanceEye;
        void BuildInstanceData()
        {
            foreach (var batch in bodies) batch.count = 0;
            foreach (var batch in sticks) batch.count = 0;
            var camera = instanceEye = ctx.MainCamera.transform.position;
            for (int i = 0; i < SEAT_COUNT; i++)
            {
                var meta = seatMeta[i];
                Matrix4x4 seat = seatStatic[i];
                Vector3 position = seat.GetColumn(3);
                // Static data uses the opening look target. Only yaw changes with the track.
                var direction = new Vector2(header.lookAtX - position.x, header.lookAtZ - position.z).normalized;
                if (direction != Vector2.zero)
                {
                    seat.m00 = seat.m22 = direction.y * seat.m11;
                    seat.m02 = direction.x * seat.m11;
                    seat.m20 = -seat.m02;
                }
                var body = bodies[meta.bodySubmesh];
                body.instances[body.count++] = new CrowdInstance { objectToWorld = seat, color = Vector4.one };
                if (seatOn[i] == 0) continue;

                int band = Mathf.Min(7, Mathf.FloorToInt(Vector3.Distance(camera, position) / 10f));
                float xy = 1f + band / 7f;
                var scale = Matrix4x4.Scale(new Vector3(xy, xy, 1));
                int code = meta.countCode;
                int first = code * (code + 1) / 2;
                for (int hand = 0; hand < 2; hand++)
                {
                    int kind = hand == 0 ? meta.hand0Type : meta.hand1Type;
                    var batch = sticks[kind - 1];
                    var grip = seat * handMats[meta.phaseLane * 2 + hand];
                    for (int j = 0; j <= code; j++)
                    {
                        // UpdatePenlight: reverse order on the left, with [3,2,1] for triples.
                        int offset = hand == 0 ? j : code - j + (code == 2 ? 1 : 0);
                        var color = palette8[(seatColorSlot[i] + offset) & 7] * meta.quantizedIntensity;
                        batch.instances[batch.count++] = new CrowdInstance
                        {
                            objectToWorld = grip * mslots[first + j] * scale,
                            color = color
                        };
                    }
                }
            }
            foreach (var batch in bodies) batch.Upload();
            foreach (var batch in sticks) batch.Upload();
            Debug.Log($"[C8] frame={header.frame} default={sticks[0].count} cutout={sticks[1].count}");
        }

        public void Dispose()
        {
            RenderPipelineManager.beginCameraRendering -= Enqueue;
            RenderPipelineManager.endCameraRendering -= EndRender;
            foreach (var batch in bodies) batch?.Dispose();
            foreach (var batch in sticks) batch?.Dispose();
            foreach (var texture in textures.Values) UnityEngine.Object.DestroyImmediate(texture);
        }
    }
}
