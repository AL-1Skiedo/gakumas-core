using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Xml;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace TrueLive.LiveRebuild
{
    public static class AssetBindingValidator
    {
        [Serializable]
        public sealed class Report
        {
            public bool ok;
            public List<string> errors = new List<string>();
            public List<string> warnings = new List<string>();
            public int totalBindings, staticBindings, noSceneKey, explicitNull;
            public int uniquePaths, ambiguousPaths;
            public int transformsChecked, transformsFailed, nearZeroScale;

            public string ToJson() => JsonUtility.ToJson(this, true);
        }

        [MenuItem("Tools/LiveRebuild/Validate Asset Binding Manifest")]
        public static void ValidateFromMenu()
        {
            var report = Run();
            EditorUtility.DisplayDialog("AssetBindingValidator",
                report.ok ? $"{report.totalBindings} 条绑定已核对，场景检查 {report.transformsChecked} 个变换"
                          : $"发现 {report.errors.Count} 项错误，详见 Console", "OK");
        }

        // 同一入口可用于菜单和 -executeMethod。
        public static Report Run()
        {
            var directory = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "manifest"));
            var report = ValidateManifest(directory);
            ValidateTransforms(report);
            report.ok = report.errors.Count == 0;
            if (report.ok)
                Debug.Log(report.ToJson());
            else
            {
                Debug.LogError(report.ToJson());
                if (Application.isBatchMode)
                    throw new InvalidDataException("AssetBindingValidator 校验失败，详见日志");
            }
            return report;
        }

        // 单独调用可在无 Unity 场景的环境中执行相同的清单检查。
        public static Report ValidateManifest(string directory)
        {
            var report = new Report();
            try
            {
                // JSON 读取器保留 null、布尔、数值和字符串的原类型，只展开所需顶层字段。
                var atlas = ReadFields(Path.Combine(directory, "MASTER-ATLAS-CONTRACT.json"),
                    "trackRows", "bundleFiles", "timelines");
                var map = ReadFields(Path.Combine(directory, "asset-binding-map.json"),
                    "schema_version", "summary", "bindings");
                if (Scalar(map["schema_version"], "number") != "2")
                    throw new InvalidDataException("不支持的 asset-binding-map schema_version");

                var owners = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var bundle in atlas["bundleFiles"].Elements())
                    foreach (var file in bundle.Elements())
                        owners.Add(JsonName(file), JsonName(bundle));

                var expected = Items(atlas["trackRows"]).ToDictionary(row => ObjectKey(row.Element("source_key")));
                var timelines = Items(atlas["timelines"]).ToDictionary(t => Field(t, "name"));
                var seen = new HashSet<(string, string, string)>();
                var paths = new Dictionary<string, HashSet<(string, string, string)>>(StringComparer.Ordinal);

                foreach (var row in Items(map["bindings"]))
                {
                    report.totalBindings++;
                    var key = ObjectKey(row.Element("object_key"));
                    if (!seen.Add(key))
                        report.errors.Add($"重复轨道键 {key}");
                    if (!expected.TryGetValue(key, out var source))
                    {
                        report.errors.Add($"契约无此轨道 {key}");
                        continue;
                    }

                    string timeline = Field(source, "timeline");
                    string kind = Field(source, "binding_kind");
                    var ownership = row.Element("original_ownership");
                    var owner = timelines[timeline];
                    var sourceBinding = NullableString(source, "sceneBinding");

                    if (Field(row, "track_key") != key.file + ":" + key.pathId ||
                        Field(row, "timeline_name") != timeline ||
                        Field(row, "track_name") != Field(source, "name") ||
                        Field(row, "track_script") != Field(source, "script") ||
                        Field(ownership, "director") != Field(owner, "director") ||
                        Field(ownership, "timeline") != Field(owner, "id") ||
                        NullableString(ownership, "parent") != NullableString(source, "parent") ||
                        !MatchesReference(ownership.Element("director_key"), Field(owner, "director"), owners) ||
                        !MatchesReference(ownership.Element("timeline_key"), Field(owner, "id"), owners) ||
                        !MatchesReference(ownership.Element("parent_key"), NullableString(source, "parent"), owners) ||
                        !MatchesReference(ownership.Element("scene_target_key"), sourceBinding, owners) ||
                        Field(ownership, "scene_binding_kind") != kind || Field(row, "binding_kind") != kind ||
                        Scalar(row.Element("hasKey"), "boolean") != Scalar(source.Element("hasKey"), "boolean") ||
                        NullableString(row, "sceneBinding") != sourceBinding)
                        report.errors.Add($"轨道身份、归属或绑定字段与契约不符 {key}");

                    var target = row.Element("binding_target");
                    switch (kind)
                    {
                        case "static":
                            report.staticBindings++;
                            if (Field(row, "binding_type") != "STATIC_SCENE_BINDING" || JsonType(target) != "object")
                            {
                                report.errors.Add($"静态绑定缺少目标或类别错误 {key}");
                                break;
                            }
                            var component = ObjectKey(target.Element("object_key"));
                            var scoped = component.file + ":" + component.pathId;
                            var path = Field(target, "full_path");
                            if (!owners.TryGetValue(component.file, out var bundle) || bundle != component.bundle ||
                                scoped != sourceBinding || Field(target, "id") != scoped ||
                                Field(target, "path_id") != component.pathId ||
                                Field(target, "go") != Field(source, "targetGo") || path != Field(source, "targetPath"))
                                report.errors.Add($"目标组件、GameObject 或展示路径与契约不符 {key}");
                            if (!paths.TryGetValue(path, out var components))
                                paths.Add(path, components = new HashSet<(string, string, string)>());
                            components.Add(component);
                            break;
                        case "no_scene_key":
                        case "explicit_null":
                            bool hasKey = kind == "explicit_null";
                            if (hasKey) report.explicitNull++;
                            else report.noSceneKey++;
                            if (Field(row, "binding_type") != (hasKey ? "EXPLICIT_NULL" : "NO_SCENE_KEY") ||
                                JsonType(target) != "null")
                                report.errors.Add($"无目标绑定的类别或空值错误 {key}");
                            break;
                        default:
                            report.errors.Add($"未知契约绑定种类 {kind}，轨道 {key}");
                            break;
                    }
                }
                foreach (var key in expected.Keys.Where(key => !seen.Contains(key)))
                    report.errors.Add($"清单缺少轨道 {key}");

                report.uniquePaths = paths.Count;
                // 同名路径、同一 GO 上不同组件均合法。这里只计数，任何查找都以对象键为准。
                report.ambiguousPaths = paths.Values.Count(targets => targets.Count > 1);
                var summary = map["summary"];
                if (Count(summary, "total_bindings") != report.totalBindings ||
                    Count(summary, "static_bindings") != report.staticBindings ||
                    Count(summary, "no_scene_key") != report.noSceneKey ||
                    Count(summary, "explicit_null") != report.explicitNull)
                    report.errors.Add("绑定汇总与逐轨计数不符");
            }
            catch (Exception e)
            {
                report.errors.Add("读取或校验清单失败 " + e.Message);
            }
            report.ok = report.errors.Count == 0;
            return report;
        }

        static Dictionary<string, XElement> ReadFields(string path, params string[] names)
        {
            var result = new Dictionary<string, XElement>(StringComparer.Ordinal);
            using (var stream = File.OpenRead(path))
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(stream, XmlDictionaryReaderQuotas.Max))
            {
                reader.MoveToContent();
                reader.ReadStartElement("root");
                while (reader.MoveToContent() == XmlNodeType.Element)
                {
                    string name = reader.LocalName;
                    if (names.Contains(name))
                        result.Add(name, (XElement)XNode.ReadFrom(reader));
                    else
                        reader.Skip();
                }
                reader.ReadEndElement();
            }
            return result;
        }

        static string JsonName(XElement node) => (string)node.Attribute("item") ?? node.Name.LocalName;
        static string JsonType(XElement node) => (string)node?.Attribute("type");
        static IEnumerable<XElement> Items(XElement node) =>
            JsonType(node) == "array" ? node.Elements() : throw new InvalidDataException("需要 JSON 数组");

        static string Scalar(XElement node, string type) => JsonType(node) == type ? node.Value :
            throw new InvalidDataException($"字段 {node?.Name.LocalName ?? "(缺失)"} 需要 JSON {type}");

        static string Field(XElement row, string name) => Scalar(row?.Element(name), "string");
        static string NullableString(XElement row, string name) =>
            JsonType(row.Element(name)) == "null" ? null : Field(row, name);
        static int Count(XElement row, string name) =>
            int.Parse(Scalar(row.Element(name), "number"), NumberStyles.None, CultureInfo.InvariantCulture);

        static bool MatchesReference(XElement value, string scopedId, Dictionary<string, string> owners)
        {
            if (scopedId == null) return JsonType(value) == "null";
            var key = ObjectKey(value);
            return key.file + ":" + key.pathId == scopedId &&
                owners.TryGetValue(key.file, out var owner) && owner == key.bundle;
        }

        static (string bundle, string file, string pathId) ObjectKey(XElement array)
        {
            var parts = Items(array).Select(item => Scalar(item, "string")).ToArray();
            if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty) ||
                !long.TryParse(parts[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ||
                id.ToString(CultureInfo.InvariantCulture) != parts[2] || id == 0)
                throw new InvalidDataException("对象键需要 Bundle、SerializedFile 和十进制 int64 字符串");
            return (parts[0], parts[1], parts[2]);
        }

        static void ValidateTransforms(Report report)
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!scene.IsValid())
            {
                report.warnings.Add("无活动场景，未检查场景变换");
                return;
            }
            foreach (var root in scene.GetRootGameObjects())
                ValidateTransformRecursive(root.transform, Matrix4x4.identity, report);
            if (report.nearZeroScale > 0)
                report.warnings.Add($"场景中 {report.nearZeroScale} 个变换含近零缩放，源资产中也存在此值");
        }

        static void ValidateTransformRecursive(Transform t, Matrix4x4 parentWorld, Report report)
        {
            report.transformsChecked++;
            var scale = t.localScale;
            if (Mathf.Abs(scale.x) < 1e-6f || Mathf.Abs(scale.y) < 1e-6f || Mathf.Abs(scale.z) < 1e-6f)
                report.nearZeroScale++;
            var world = parentWorld * Matrix4x4.TRS(t.localPosition, t.localRotation, scale);
            if (!MatricesMatch(world, t.localToWorldMatrix))
            {
                report.transformsFailed++;
                report.errors.Add("世界仿射矩阵含非有限值或与父链乘积不符 " + FullPath(t));
            }
            for (int i = 0; i < t.childCount; i++)
                ValidateTransformRecursive(t.GetChild(i), world, report);
        }

        // 直接比较 16 项，保留镜像和剪切，不从世界矩阵反推旋转或缩放。
        internal static bool MatricesMatch(Matrix4x4 expected, Matrix4x4 actual)
        {
            for (int i = 0; i < 16; i++)
            {
                float a = expected[i], b = actual[i];
                if (float.IsNaN(a) || float.IsInfinity(a) || float.IsNaN(b) || float.IsInfinity(b) ||
                    Math.Abs(a - b) > 1e-5f + 1e-5f * Math.Max(Math.Abs(a), Math.Abs(b)))
                    return false;
            }
            return true;
        }

        static string FullPath(Transform t)
        {
            var parts = new List<string>();
            for (var cur = t; cur != null; cur = cur.parent)
                parts.Add(cur.name);
            parts.Reverse();
            return string.Join("/", parts);
        }
    }
}

