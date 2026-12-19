using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// 只从 RunR4Volume 调用。栈来自当前相机正常后期前的既有 pass，纹理从同次正常渲染的 URP 所有者读取。
internal static class Task004R4PostProcessEvidence
{
    const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Serializable] internal sealed class Parameter
    {
        public string name, type, valueJson, enumValue;
        public bool overrideState;
        public TextureInfo texture;
    }
    [Serializable] internal sealed class ComponentInfo
    {
        public string type, isActive;
        public bool active;
        public Parameter[] parameters;
    }
    [Serializable] internal sealed class TextureInfo
    {
        public string name, format, dimension, filter, wrap, assetPath;
        public int id, width, height, mipCount;
        public bool present;
    }
    [Serializable] internal sealed class Mip
    {
        public string file, sha256, rawSha256, format="little-endian RGBA32F, native AsyncGPUReadback row order";
        public int width, height, bytes;
    }
    [Serializable] internal sealed class Lut
    {
        public TextureInfo rendererOwner, builderOwner, postProcessOwner, globalInternalLut;
        public bool ownersAgree;
        public string globalObservation;
        public Mip mip0;
    }
    [Serializable] internal sealed class VectorParam { public string name; public Vector4 value; }
    [Serializable] internal sealed class MaterialInfo
    {
        public string shader;
        public string[] keywords;
        public Vector4 lutParams, userLutParams;
        public TextureInfo userLut;
        public Mip userLutMip0;
        public VectorParam[] vectors;
    }
    [Serializable] internal sealed class Observation
    {
        public string schema="task004-r4-post-processing/1", camera, renderer, gradingMode;
        public string observation="VolumeManager.stack in saved normal camera pass before post; pass owners, shader globals and configured materials inspected after that Camera.Render and before any diagnostic render.";
        public int frame, lutSize, cameraId;
        public bool cameraPostProcessing;
        public ComponentInfo[] volume;
        public Lut lut;
        public MaterialInfo uber, builder;
    }

    internal static Observation ObserveStack(ref RenderingData data)
    {
        var manager=VolumeManager.instance;
        var stack=manager.stack;
        var camera=data.cameraData.camera;
        var components=manager.baseComponentTypeArray.OrderBy(t=>t.FullName,StringComparer.Ordinal)
            .Select(t=>stack.GetComponent(t)).Where(c=>c).Select(Describe).ToArray();
        return new Observation {
            camera=camera.name,cameraId=camera.GetInstanceID(),renderer=data.cameraData.renderer.GetType().FullName,
            gradingMode=data.postProcessingData.gradingMode.ToString(),lutSize=data.postProcessingData.lutSize,
            cameraPostProcessing=data.cameraData.postProcessEnabled,volume=components
        };
    }

    static ComponentInfo Describe(VolumeComponent component)
    {
        Type type=component.GetType();
        var fields=type.GetFields(Fields).Where(f=>typeof(VolumeParameter).IsAssignableFrom(f.FieldType)).ToArray();
        var parameters=new List<Parameter>();
        foreach (var parameter in component.parameters)
        {
            if (parameter==null) throw new InvalidDataException("Volume 栈含空参数 "+type.FullName);
            var field=fields.FirstOrDefault(f=>ReferenceEquals(f.GetValue(component),parameter));
            Type parameterType=parameter.GetType();
            object value=parameterType.GetProperty("value",Fields)?.GetValue(parameter);
            parameters.Add(new Parameter {
                name=field==null ? "parameters["+parameters.Count+"]" : field.Name,
                type=parameterType.FullName, overrideState=parameter.overrideState, valueJson=JsonUtility.ToJson(parameter),
                enumValue=value is Enum ? value.ToString() : null, texture=value is Texture texture ? Describe(texture) : null
            });
        }
        var isActive=type.GetMethod("IsActive",Fields,null,Type.EmptyTypes,null);
        return new ComponentInfo {type=type.FullName,active=component.active,
            isActive=isActive==null ? "not-implemented" : (bool)isActive.Invoke(component,null) ? "true" : "false",
            parameters=parameters.ToArray()};
    }

    static TextureInfo Describe(Texture texture)
    {
        if (!texture) return new TextureInfo();
        return new TextureInfo {present=true,id=texture.GetInstanceID(),name=texture.name,width=texture.width,height=texture.height,
            format=texture.graphicsFormat.ToString(),dimension=texture.dimension.ToString(),mipCount=texture.mipmapCount,
            filter=texture.filterMode.ToString(),wrap=texture.wrapMode.ToString(),assetPath=AssetDatabase.GetAssetPath(texture)};
    }

    static object Get(object owner,string name)
    {
        var type=owner.GetType();
        object value=type.GetField(name,Fields)?.GetValue(owner) ?? type.GetProperty(name,Fields)?.GetValue(owner);
        return value ?? throw new InvalidDataException("缺 URP 14 对象 "+type.FullName+"."+name);
    }

    static string Hash(byte[] bytes)
    {
        using (var hash=SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
    }

    static Mip SaveMip(Texture source,string directory,string file)
    {
        var request=AsyncGPUReadback.Request(source,0,TextureFormat.RGBAFloat);
        request.WaitForCompletion();
        if (request.hasError) throw new IOException("GPU LUT mip0 读回失败 "+source.name);
        byte[] raw=request.GetData<byte>().ToArray();
        if (source.dimension!=TextureDimension.Tex2D || raw.Length!=checked(source.width*source.height*16))
            throw new InvalidDataException("LUT 读取尺寸错误 "+source.name);
        string path=Path.Combine(directory,file);
        using (var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write))
        using (var gzip=new GZipStream(stream,System.IO.Compression.CompressionLevel.Fastest)) gzip.Write(raw,0,raw.Length);
        return new Mip {file=file,rawSha256=Hash(raw),sha256=Hash(File.ReadAllBytes(path)),width=source.width,height=source.height,bytes=raw.Length};
    }

    static MaterialInfo Describe(Material material,params string[] vectorNames)
    {
        return new MaterialInfo {shader=material.shader.name,
            keywords=material.enabledKeywords.Select(k=>k.name).OrderBy(k=>k,StringComparer.Ordinal).ToArray(),
            lutParams=material.GetVector("_Lut_Params"),vectors=vectorNames.Select(n=>new VectorParam{name=n,value=material.GetVector(n)}).ToArray()};
    }

    internal static string Save(Observation evidence,Camera camera,int frame,string path)
    {
        if (evidence==null || evidence.cameraId!=camera.GetInstanceID() || !evidence.cameraPostProcessing)
            throw new InvalidDataException("缺正常相机的后期栈");
        string directory=Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        evidence.frame=frame;
        var renderer=camera.GetUniversalAdditionalCameraData().scriptableRenderer;
        var lutPass=Get(renderer,"colorGradingLutPass");
        var postPass=Get(renderer,"postProcessPass");
        var owner=((RTHandle)Get(renderer,"colorGradingLut")).rt;
        var builderOwner=((RTHandle)Get(lutPass,"m_InternalLut")).rt;
        var postOwner=((RTHandle)Get(postPass,"m_InternalLut")).rt;
        var global=Shader.GetGlobalTexture("_InternalLut");
        bool agree=owner && owner==builderOwner && owner==postOwner;
        if (!agree) throw new InvalidDataException("URP 的 LUT builder 与 PostProcessPass 目标不一致");
        evidence.lut=new Lut {rendererOwner=Describe(owner),builderOwner=Describe(builderOwner),postProcessOwner=Describe(postOwner),
            ownersAgree=agree,globalInternalLut=Describe(global),globalObservation=!global ? "unavailable-after-render" :
                global==owner ? "global-texture-equals-pass-owner" : "global-texture-differs-after-render",
            mip0=SaveMip(owner,directory,"internal-lut-mip0.rgba32f.gz")};

        var uber=(Material)Get(Get(postPass,"m_Materials"),"uber");
        evidence.uber=Describe(uber,"_Bloom_Params","_Vignette_Params1","_Vignette_Params2","_Distortion_Params1","_Chroma_Params");
        evidence.uber.userLutParams=uber.GetVector("_UserLut_Params");
        var user=uber.GetTexture("_UserLut");
        evidence.uber.userLut=Describe(user);
        if (user) evidence.uber.userLutMip0=SaveMip(user,directory,"user-lut-mip0.rgba32f.gz");

        bool hdr=evidence.gradingMode==ColorGradingMode.HighDynamicRange.ToString();
        var builder=(Material)Get(lutPass,hdr?"m_LutBuilderHdr":"m_LutBuilderLdr");
        evidence.builder=Describe(builder,"_ColorBalance","_ColorFilter","_ChannelMixerRed","_ChannelMixerGreen","_ChannelMixerBlue",
            "_HueSatCon","_Lift","_Gamma","_Gain","_Shadows","_Midtones","_Highlights","_ShaHiLimits","_SplitShadows","_SplitHighlights");
        File.WriteAllText(path,JsonUtility.ToJson(evidence,true));
        return Hash(File.ReadAllBytes(path));
    }
}
