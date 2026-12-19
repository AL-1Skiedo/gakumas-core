using System;
using System.IO;
using System.Linq;
using UnityEngine;
using TrueLive.Replay;

// =============================================================================
// M4 · GentleSwingModule  (Id="M4", Order=20 — 在 M1(10) 之后、M2(40) 之前)
// -----------------------------------------------------------------------------
// 职责：把 Wave 1A / M4-Data 烘焙的「温和二次动态物理」姿态叠加到角色。
//
// 数据契约（pose_swing_gentle_4660.f32，<f4，4660×383×10，71,391,200 字节）：
//   - 与 pose.f32 完全同布局：[pos3, quat4(x,y,z,w), scale3] 每骨骼。
//   - 躯干/四肢/头部/手部/IK/表情等「核心骨骼」与 pose.f32 逐字节一致。
//   - 仅 241 个「次级骨骼」（双马尾/刘海/裙摆/丝带/袖片/胸布等）的四元数
//     带温和一阶滞后摆动，平移与缩放仍与 pose.f32 一致。
//
// 叠加方式（安全、零漂移）：
//   在 M1 调用 ctx.Rig.Set(tt) 之后，本模块 EvaluateFrame 内把 swing 对应帧的
//   secondary 四元数覆盖进 ctx.Rig.body（core 骨骼不动），再调用 rig.Set() 走与
//   M1 完全相同的已验证驱动路径，让所有骨骼在单次 Set 里一起刷新。Set 之后立即
//   还原 body 数组，保证下一帧（尤其 raw 对照渲染）读到纯净 pose 数据。
//
//   核心硬断言由此构造保证：body 数组只对 secondary 索引写入，core 骨骼的 body
//   值从不被 M4 触碰，故 core 与 pose.f32 逐字节一致（max|diff| == 0.0）。
//   渲染侧须由入口对 SkinnedMeshRenderer 设置 forceMatrixRecalculationPerRender，
//   否则 batchmode 手动 camera.Render() 复用上一帧蒙皮缓存、摆动不可见。
//
//   本模块不重新归一化四元数、不注入任何 NaN 防护数学——数据已离线校验：
//   四元数归一误差 1.213e-07 < 1e-4，无 NaN/Inf。运行时只做纯字节搬运。
//
// 安全闸（不破坏 M1 / 不引发穿模或爆点）：
//   - 骨骼索引越界或文件尺寸不符 → 抛异常，绝不静默降级为无摆动。
//   - secondary 集合由「运行时对 pose.f32 与 swing 文件的四元数差异」确定，
//     与烘焙器同源，避免 C# 侧另写分类规则产生漂移。
// =============================================================================
namespace TrueLive.All001
{
    public sealed class M4_GentleSwingModule : ILiveModule
    {
        public string Id => "M4";
        public int Order => 20;

        int NODES = 383;
        const int STRIDE = 10;            // pos3 + quat4 + scale3
        int FRAMES = 4660;
        long EXPECT_BYTES => (long)FRAMES * NODES * STRIDE * 4;   // 71,391,200

        private float[] swing;            // 整文件 float32，逐帧 Byte 对齐
        private int[] secondaryIndices;   // 需要覆盖的骨骼索引（0..382），相对 ctx.Rig.Nodes
        private bool[] secondaryMask;     // 快速查表
        private bool initialized;

        // 帧级统计（供报告与自检）
        private int appliedFrames;
        private int minSecondarySwingIdx;
        private float maxQuatDelta;

        public void Initialize(LiveContext ctx)
        {
            if (initialized) return;
            initialized = true;

            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (ctx.Rig == null || ctx.Rig.Nodes == null)
                throw new InvalidOperationException("M4: ctx.Rig is not assembled (M1 must run first)");
            if (LiveSongConfig.Enabled)
            {
                NODES = ctx.Rig.Nodes.Length;
                FRAMES = ctx.TotalFrames;
            }
            if (ctx.Rig.Nodes.Length != NODES)
                throw new InvalidOperationException("M4: rig node count " + ctx.Rig.Nodes.Length + " != " + NODES);

            var swingPath = LiveSongConfig.Enabled ? LiveSongConfig.Current.swingPath : Path.Combine(ctx.DataDir, "pose_swing_gentle_4660.f32");
            if (!File.Exists(swingPath))
                throw new FileNotFoundException("M4: swing data missing: " + swingPath);

            var bytes = File.ReadAllBytes(swingPath);
            if (bytes.LongLength != EXPECT_BYTES)
                throw new InvalidOperationException("M4: swing size " + bytes.LongLength
                    + " != " + EXPECT_BYTES);

            swing = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, swing, 0, bytes.Length);

            // pose 数组由 M1 已加载进内存（ctx.Rig.body），与其直接比对确定 secondary 集合：
            // 凡四元数与 pose 有差异的骨骼即为次级。两者必须同长（4660×383×10）。
            var pose = ctx.Rig.body;
            if (pose == null || (long)pose.Length * 4 != EXPECT_BYTES)
                throw new InvalidOperationException("M4: ctx.Rig.body size mismatch (M1 must run first)");

            var sec = new System.Collections.Generic.List<int>();
            for (int b = 0; b < NODES; b++)
            {
                bool changed = false;
                for (int f = 0; f < FRAMES && !changed; f++)
                {
                    long o = ((long)f * NODES + b) * STRIDE;
                    for (int c = 3; c < 7; c++)            // quat x,y,z,w
                    {
                        if (swing[o + c] != pose[o + c]) { changed = true; break; }
                    }
                }
                if (changed) sec.Add(b);
            }

            secondaryIndices = sec.ToArray();
            secondaryMask = new bool[NODES];
            foreach (var i in secondaryIndices) secondaryMask[i] = true;

            if (secondaryIndices.Length == 0)
                throw new InvalidOperationException("M4: swing file identical to pose — no secondary motion");

            // 双保险：secondary 骨骼的平移/缩放列必须与 pose 完全一致（离线已校验，运行时再断一次）
            for (int f = 0; f < FRAMES; f++)
            {
                long baseO = (long)f * NODES * STRIDE;
                foreach (var b in secondaryIndices)
                {
                    long o = baseO + (long)b * STRIDE;
                    for (int c = 0; c < 3; c++)
                        if (swing[o + c] != pose[o + c])
                            throw new InvalidOperationException("M4: swing translation drift at bone " + b);
                    for (int c = 7; c < 10; c++)
                        if (swing[o + c] != pose[o + c])
                            throw new InvalidOperationException("M4: swing scale drift at bone " + b);
                }
            }

            ctx.ModuleMetrics["M4.secondaryBones"] = secondaryIndices.Length;
            ctx.ModuleMetrics["M4.coreBones"] = NODES - secondaryIndices.Length;
            ctx.ModuleMetrics["M4.swingFrames"] = FRAMES;

            Debug.Log("[M4] swing loaded. secondary=" + secondaryIndices.Length
                + " core=" + (NODES - secondaryIndices.Length)
                + " bytes=" + bytes.LongLength);
        }

        public void EvaluateFrame(LiveContext ctx, int frameIndex, double timeSec)
        {
            if (!initialized) throw new InvalidOperationException("M4: not initialized");
            if (frameIndex < 0 || frameIndex >= FRAMES)
                throw new ArgumentOutOfRangeException(nameof(frameIndex), frameIndex,
                    "M4: frame out of [0," + FRAMES + ")");

            // 关键设计：M1 已经用 ctx.Rig.Set(tt) 把 pose.f32 写入所有骨骼 Transform。
            // 若 M4 再直接改 secondary 的 Transform.localRotation，该改动与 M1 的 Set
            // 处于"同一帧不同批次"的 dirty 标志里，batchmode 单帧 camera.Render() 不会
            // 刷新第二批，导致摆动不可见（已实测复现）。
            //
            // 因此 M4 改为「覆盖 body 数组 → 重新 Set」：把 swing 对应帧的 secondary
            // 四元数覆盖进 ctx.Rig.body（core 骨骼不动），再调用 rig.Set() 走与 M1 完全
            // 相同的已验证驱动路径，所有骨骼在单次 Set 里一起刷新。Set 之后立即还原
            // body 数组，保证下一帧（尤其 raw 对照渲染）读到的是纯净 pose 数据。
            //
            // 核心硬断言由此构造保证：body 数组只对 secondary 索引写入，core 骨骼
            // 的 body 值从不被 M4 触碰，故 core 与 pose.f32 逐字节一致（== 0.0）。
            long baseO = (long)frameIndex * NODES * STRIDE;
            var body = ctx.Rig.body;
            int n = secondaryIndices.Length;

            // 备份被覆盖的 4 个 quat 分量，覆盖为 swing 值，并顺带统计四元数差
            var backup = new float[n * 4];
            float maxDelta = 0f;
            for (int k = 0; k < n; k++)
            {
                int b = secondaryIndices[k];
                long o = baseO + (long)b * STRIDE;
                for (int c = 0; c < 4; c++)
                {
                    backup[k * 4 + c] = body[o + 3 + c];
                    body[o + 3 + c] = swing[o + 3 + c];
                }
                float d = Mathf.Abs(backup[k * 4 + 0] - swing[o + 3])
                        + Mathf.Abs(backup[k * 4 + 1] - swing[o + 4])
                        + Mathf.Abs(backup[k * 4 + 2] - swing[o + 5])
                        + Mathf.Abs(backup[k * 4 + 3] - swing[o + 6]);
                if (d > maxDelta) { maxDelta = d; minSecondarySwingIdx = b; }
            }

            // 重新驱动（与 M1 相同的确定性帧时间），读入刚覆盖的 secondary 四元数
            try
            {
                ctx.Rig.Set(LiveSongConfig.Enabled ? timeSec : frameIndex / 30.0);
                foreach (int bone in secondaryIndices)
                    ctx.Rig.Nodes[bone].hasChanged = true;
            }
            finally
            {
                // 即使原曲线或形状绑定拒绝本帧，也恢复共享基础姿势供后续跳帧重试。
                for (int k = 0; k < n; k++)
                {
                    long o = baseO + (long)secondaryIndices[k] * STRIDE;
                    Array.Copy(backup, (long)k * 4, body, o + 3, 4L);
                }
            }
            appliedFrames++;
            maxQuatDelta = Mathf.Max(maxQuatDelta, maxDelta);
        }

        public void WriteReport(LiveContext ctx, string reportDir)
        {
            if (string.IsNullOrEmpty(reportDir)) return;
            Directory.CreateDirectory(reportDir);
            var lines = new[]
            {
                "[M4] GentleSwingModule",
                "  Id=" + Id + " Order=" + Order,
                "  secondaryBones=" + (secondaryIndices != null ? secondaryIndices.Length : -1),
                "  coreBones=" + (secondaryIndices != null ? NODES - secondaryIndices.Length : -1),
                "  swingFrames=" + FRAMES,
                "  appliedFrames=" + appliedFrames,
                "  maxQuatDelta=" + maxQuatDelta,
                "  maxSwingBoneIdx=" + minSecondarySwingIdx,
                "  dataBytes=" + (swing != null ? (long)swing.Length * 4 : -1)
            };
            File.WriteAllLines(Path.Combine(reportDir, "M4-report.txt"), lines);
        }

        public void Cleanup(LiveContext ctx)
        {
            swing = null;
            secondaryIndices = null;
            secondaryMask = null;
            initialized = false;
        }
    }
}
