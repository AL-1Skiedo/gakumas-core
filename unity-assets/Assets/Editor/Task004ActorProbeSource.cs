using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;

namespace TrueLive.All001
{
    // all-001 的单角色场馆探针。六个历史角色 draw 共用 Head 的七向量。
    internal sealed class Task004ActorProbeSource
    {
        [Serializable]
        private sealed class Data
        {
            public Vector3[] positions;
            public int[] indices;
            public float[] coefficients, matrices;
        }

        private readonly Data data;
        private readonly Transform head;
        private readonly Vector4[] shaderSH = new Vector4[7];
        private readonly float[] coefficients = new float[27];
        private int lastCell = -1;
        private bool reportedOutside;

        public Task004ActorProbeSource(LiveContext context)
        {
            head = (context.Rig?.Nodes??context.CastNodes[0]).Single(n => n != null && n.name == "Head");
            var path = Path.Combine(context.DataDir, "task004-r2-actor-probes.json.gz");
            using (var file = File.OpenRead(path))
            using (var hash = SHA256.Create())
            {
                var actual = BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "");
                if (!LiveSongConfig.Enabled && !string.Equals(actual, "7ab76a352e774db23d7815c3a5887a6aed14d337003d0adf50b50c750d82d3df", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("错误的 all-001 场馆探针哈希: " + actual);
                if(LiveSongConfig.Enabled && !string.IsNullOrEmpty(LiveSongConfig.Current.probeSHA256) &&
                   !string.Equals(actual,LiveSongConfig.Current.probeSHA256,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Venue probe SHA256");
                file.Position = 0;
                using (var gzip = new GZipStream(file, CompressionMode.Decompress))
                using (var reader = new StreamReader(gzip))
                    data = JsonUtility.FromJson<Data>(reader.ReadToEnd());
            }
            if (data?.positions==null || data.positions.Length==0 || data.coefficients?.Length != data.positions.Length*27 ||
                data.indices==null || data.indices.Length%4!=0 || data.matrices?.Length != data.indices.Length*3)
                throw new InvalidDataException("场馆探针数组不完整");
        }

        public static void Disable() => Shader.SetGlobalFloat("_Task004UseVenueSH", 0f);

        private bool Inside(int cell, Vector3 world, out Vector4 weights)
        {
            weights = Vector4.zero;
            int last = data.indices[cell * 4 + 3];
            if (last < 0) return false; // -1/-2 是外侧 Hull，无第四个探针。
            Vector3 delta = world - data.positions[last];
            for (int i = 0; i < 3; ++i)
            {
                int row = 12 * cell + 4 * i;
                weights[i] = data.matrices[row] * delta.x + data.matrices[row + 1] * delta.y + data.matrices[row + 2] * delta.z;
            }
            weights.w = 1f - (weights.x + weights.y + weights.z);
            return weights.x >= 0f && weights.y >= 0f && weights.z >= 0f && weights.w >= 0f;
        }

        private bool TrySample(Vector3 world, out Vector4 weights)
        {
            weights = Vector4.zero;
            if (lastCell < 0 || !Inside(lastCell, world, out weights))
            {
                lastCell = -1;
                for (int i = 0; i < data.indices.Length / 4; ++i)
                    if (Inside(i, world, out weights)) { lastCell = i; break; }
            }
            if (lastCell < 0) return false;
            Array.Clear(coefficients, 0, coefficients.Length);
            for (int corner = 0; corner < 4; ++corner)
            {
                int start = 27 * data.indices[4 * lastCell + corner];
                for (int i = 0; i < 27; ++i) coefficients[i] += weights[corner] * data.coefficients[start + i];
            }
            for (int rgb = 0; rgb < 3; ++rgb)
            {
                int k = rgb * 9;
                shaderSH[rgb] = new Vector4(coefficients[k+3], coefficients[k+1], coefficients[k+2], coefficients[k] - coefficients[k+6]);
                shaderSH[rgb+3] = new Vector4(coefficients[k+4], coefficients[k+5], 3f * coefficients[k+6], coefficients[k+7]);
            }
            shaderSH[6] = new Vector4(coefficients[8], coefficients[17], coefficients[26], 1);
            return true;
        }

        internal bool Sample(Vector3 world,Vector4[] output)
        {
            if(!TrySample(world,out _))return false;
            Array.Copy(shaderSH,output,shaderSH.Length);
            return true;
        }
        public void Upload(int frame)
        {
            var world = head.position;
            if (!TrySample(world, out var weights))
            {
                Disable();
                if (!reportedOutside)
                    Debug.LogWarning("[Task004 SH] Head 落在已验证内部四面体外，使用 UnityPerDraw。frame=" + frame + " head=" + world.ToString("R"));
                reportedOutside = true;
                return;
            }
            reportedOutside = false;
            Shader.SetGlobalVectorArray("_Task004VenueSH", shaderSH);
            Shader.SetGlobalFloat("_Task004UseVenueSH", 1f);
            if (frame == 15 || frame == 555 || frame == 2100 || frame == 2375)
                Debug.Log("[Task004 SH] frame=" + frame + " head=" + world.ToString("R") + " cell=" + lastCell +
                          " weights=" + weights.ToString("R") + " SH=" + string.Join(" ", shaderSH.Select(v => v.ToString("R"))));
        }
    }
}
