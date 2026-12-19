using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;

namespace TrueLive.Replay
{
    /// Applies serialized controls to the current actor after its rig and materials have been set.
    public sealed class LivePerformance : IDisposable
    {
        [Serializable] sealed class Data
        {
            public string face, channels;
            public int vertices;
            public Binding[] bindings;
            public Layer[] layers;
            public Effect[] effects;
            public Curve sweat;
            public double start, speed, clipIn, duration;
        }
        [Serializable] sealed class Binding { public string camera; }
        [Serializable] sealed class Layer { public string material, texture; public float defaultWeight; }
        [Serializable] public sealed class Curve
        {
            public double offset;
            public double[] times, coefficients;
            public float Sample(double clock)
            {
                double time = clock + offset;
                int i = Array.BinarySearch(times, time);
                if (i < 0) i = Math.Max(0, ~i - 1);
                int k = 4 * i;
                double dt = time - times[i];
                if (times[i] < -1e30) return (float)coefficients[k + 3];
                return (float)(((coefficients[k]*dt + coefficients[k+1])*dt + coefficients[k+2])*dt + coefficients[k+3]);
            }
        }
        [Serializable] sealed class Effect
        {
            public string material;
            public int rows, columns;
            public double start, duration, fps;
            public Map[] maps;
            [NonSerialized] public int[] indices;
            [NonSerialized] public Material target;
            [NonSerialized] public int previous = -1;
        }
        [Serializable] sealed class Map
        {
            public string property, name, file;
            public int width, height, mips, filter, wrap;
            public bool linear;
            [NonSerialized] public Texture2D texture;
            [NonSerialized] public Texture original;
        }

        readonly Data data;
        readonly HashSet<string> bound;
        readonly Transform marker, hips, root;
        readonly SkinnedMeshRenderer renderer;
        readonly Mesh source;
        Mesh mesh;
        Vector2[] originalUV, uv;
        Material[][] layerTargets;
        bool initialized;
        public int HeightBindings => bound.Count;
        public float LayerWeight { get; private set; }
        public int ActiveEffects { get; private set; }
        public LivePerformance(string path, string faceKey, CandidateRig rig)
        {
            data = JsonUtility.FromJson<Data>(File.ReadAllText(path));
            renderer = rig.actor.Face;
            source = renderer.sharedMesh;
            if (data.face != faceKey || source.vertexCount != data.vertices)
                throw new InvalidDataException("Performance asset and face mesh differ");
            bound = new HashSet<string>(data.bindings.Select(b => b.camera));
            root = rig.Root.transform;
            if (bound.Count > 0)
            {
                marker = rig.Nodes.Single(n => n.name == "BodyScaleRatio_DIS");
                hips = rig.Nodes.Single(n => n.name == "Hips");
            }
            try
            {
                var directory = Path.GetDirectoryName(path);
                var raw = File.ReadAllBytes(Path.Combine(directory, data.channels));
                if (raw.Length != data.vertices * 6 * sizeof(float)) throw new InvalidDataException("Invalid face channels");
                var channels = new float[raw.Length / sizeof(float)];
                Buffer.BlockCopy(raw, 0, channels, 0, raw.Length);
                var tangents = new Vector4[data.vertices];
                var uv1 = new Vector2[data.vertices];
                for (int i=0,k=0; i<data.vertices; ++i,k+=6)
                {
                    tangents[i] = new Vector4(channels[k], channels[k+1], channels[k+2], channels[k+3]);
                    uv1[i] = new Vector2(channels[k+4], channels[k+5]);
                }
                mesh = UnityEngine.Object.Instantiate(source);
                mesh.tangents = tangents;
                mesh.uv2 = uv1;
                originalUV = mesh.uv;
                uv = (Vector2[])originalUV.Clone();
                renderer.sharedMesh = mesh;
                foreach (var effect in data.effects)
                foreach (var map in effect.maps)
                {
                    var texture = map.texture = new Texture2D(map.width, map.height, TextureFormat.BC7, map.mips, map.linear);
                    texture.name = map.name;
                    texture.filterMode = (FilterMode)map.filter;
                    texture.wrapMode = (TextureWrapMode)map.wrap;
                    texture.LoadRawTextureData(File.ReadAllBytes(Path.Combine(directory, map.file)));
                    texture.Apply(false, true);
                }
                Debug.Log($"[LivePerformance] cameras={bound.Count} vertices={data.vertices} overrides={data.effects.Length} layers={data.layers.Length}");
            }
            catch { Dispose(); throw; }
        }

        // Resolve only after material initialization. Keep the native shader's UV0
        // sampling and remap only vertices referenced by the animated submeshes.
        void BindMaterials()
        {
            var materials = renderer.sharedMaterials;
            layerTargets = data.layers.Select(layer => materials.Where(m => m.name == layer.material).Distinct().ToArray()).ToArray();
            for (int i=0; i<layerTargets.Length; i++)
            {
                if (layerTargets[i].Length == 0) throw new InvalidDataException("Missing face layer " + data.layers[i].material);
                foreach (var target in layerTargets[i])
                {
                    var tex = target.GetTexture("_LayerMap");
                    if (!tex || tex.name != data.layers[i].texture)
                        throw new InvalidDataException("Layer map identity mismatch on " + target.name);
                    target.EnableKeyword("_LAYERMAP_ON");
                }
            }
            foreach (var effect in data.effects)
            {
                int slot = Array.FindIndex(materials, m => m.name == effect.material);
                if (slot < 0) throw new InvalidDataException("Missing effect target " + effect.material);
                effect.target = materials[slot];
                effect.indices = mesh.GetIndices(slot).Distinct().ToArray();
                foreach (var map in effect.maps) map.original = effect.target.GetTexture(map.property);
            }
            initialized = true;
        }

        public Vector3 Evaluate(double time, string camera, Vector3 position)
        {
            if (!initialized) BindMaterials();
            for (int i=0; i<layerTargets.Length; i++)
            {
                LayerWeight = data.sweat != null && data.sweat.times != null && data.sweat.times.Length > 0
                    ? data.sweat.Sample(time) : data.layers[i].defaultWeight;
                foreach (var target in layerTargets[i]) target.SetFloat("_LayerWeight", LayerWeight);
            }
            bool dirty = false;
            ActiveEffects = 0;
            foreach (var effect in data.effects)
            {
                double elapsed = (time-data.start)*data.speed + data.clipIn - effect.start;
                bool active = time >= data.start && time < data.start + data.duration && elapsed >= 0 && elapsed < effect.duration;
                int tile = active ? (int)Math.Floor(elapsed * effect.fps) % (effect.columns * effect.rows) : -1;
                if (active) ++ActiveEffects;
                if (tile == effect.previous) continue;
                effect.previous = tile;
                dirty = true;
                foreach (var map in effect.maps) effect.target.SetTexture(map.property, active ? map.texture : map.original);
                int column = tile % effect.columns, row = effect.rows - 1 - tile / effect.columns;
                foreach (int i in effect.indices)
                {
                    var p = originalUV[i];
                    uv[i] = active ? new Vector2((p.x+column)/effect.columns, (p.y+row)/effect.rows) : p;
                }
            }
            if (dirty) mesh.uv = uv;
            if (!bound.Contains(camera)) return position;
            // BodyScaleRatio_DIS uses a decimetre unit. Hips-PosXZ excludes hip height.
            var pivot = hips.position;
            pivot.y = root.position.y;
            double ratio = marker.localPosition.y / 0.1;
            if (!(ratio > 0)) throw new InvalidDataException("Invalid body height ratio");
            float Scale(float p, float a) => (float)(a + ((double)p-a)*ratio);
            return new Vector3(Scale(position.x,pivot.x), Scale(position.y,pivot.y), Scale(position.z,pivot.z));
        }

        public void Dispose()
        {
            foreach (var effect in data.effects)
            foreach (var map in effect.maps)
            {
                if (effect.target && effect.previous >= 0) effect.target.SetTexture(map.property, map.original);
                Release(map.texture);
            }
            if (renderer && renderer.sharedMesh == mesh) renderer.sharedMesh = source;
            Release(mesh);
        }
        static void Release(UnityEngine.Object obj)
        {
            if (!obj) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
