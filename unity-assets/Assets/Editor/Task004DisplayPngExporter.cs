using System;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;

// 从完成后期的线性浮点颜色开始编码。RGB24 保留给旧统计和原码对照。
internal static class Task004DisplayPngExporter
{
    [Serializable] internal sealed class Receipt
    {
        public string beforeRtSha256, afterRtSha256, displayPngSha256, rawPngSha256, rawPngFile;
    }

    internal static byte EncodeChannel(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value)) throw new InvalidDataException("PNG 输入含非有限分量");
        double linear = Math.Max(0.0, Math.Min(1.0, value));
        double encoded = linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;
        return (byte)Math.Round(encoded * 255.0, MidpointRounding.ToEven);
    }

    static byte[] ReadFloat(RenderTexture target)
    {
        var pixels = new Texture2D(target.width, target.height, TextureFormat.RGBAFloat, false, true);
        var previous = RenderTexture.active;
        try
        {
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
            return pixels.GetRawTextureData<byte>().ToArray();
        }
        finally
        {
            RenderTexture.active = previous;
            UnityEngine.Object.DestroyImmediate(pixels);
        }
    }

    static string Hash(byte[] bytes)
    {
        using (var hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    static byte[] Encode(byte[] raw, int width, int height)
    {
        var values = new float[checked(width * height * 4)];
        Buffer.BlockCopy(raw, 0, values, 0, raw.Length);
        var rgb = new byte[checked(width * height * 3)];
        for (int source = 0, output = 0; output < rgb.Length; source += 4, output += 3)
        {
            rgb[output] = EncodeChannel(values[source]);
            rgb[output + 1] = EncodeChannel(values[source + 1]);
            rgb[output + 2] = EncodeChannel(values[source + 2]);
        }
        var texture = new Texture2D(width, height, TextureFormat.RGB24, false, true);
        try
        {
            texture.LoadRawTextureData(rgb);
            return DeclareSrgb(texture.EncodeToPNG());
        }
        finally { UnityEngine.Object.DestroyImmediate(texture); }
    }

    // Optional display export only. Rendering, validation and the legacy diagnostics stay full resolution.
    static ushort[] displayHalf;
    // The exporter is synchronous. Keep a single set of CPU-readable textures
    // and borrow their raw storage only until the parallel loop has joined.
    static Texture2D displayInput,displayOutput,referenceOutput;
    static RenderTexture pendingSource;
    static string pendingPath;
    static Task004DisplayPngExporter()
    {
        UnityEditor.EditorApplication.quitting+=ReleaseDisplay;
        UnityEditor.AssemblyReloadEvents.beforeAssemblyReload+=ReleaseDisplay;
    }
    static void ReleaseDisplay()
    {
        pendingSource=null;
        pendingPath=null;
        if (displayInput) UnityEngine.Object.DestroyImmediate(displayInput);
        if (displayOutput) UnityEngine.Object.DestroyImmediate(displayOutput);
        if (referenceOutput) UnityEngine.Object.DestroyImmediate(referenceOutput);
        displayInput=displayOutput=referenceOutput=null;
    }
    static Texture2D BufferTexture(int w,int h,TextureFormat format)
    {
        return new Texture2D(w,h,format,false,true){hideFlags=HideFlags.HideAndDontSave};
    }
    internal static bool Box2 => Environment.GetEnvironmentVariable("GENERIC_DISPLAY_BOX2")=="1";
    // Both the manifest and the encoder use the actual post-composite RT.
    // A 4n+2 raster has one guard row per side for an even output height.
    internal static (int width,int height,int trim) Layout(RenderTexture source)
    {
        int width=source.width,height=source.height;
        if (!Box2) return (width,height,0);
        if (source.format!=RenderTextureFormat.ARGBHalf || (width&1)!=0 || height<4)
            throw new InvalidDataException("BOX2 requires even-width ARGBHalf input");
        int border=(height%4)/2;
        if ((height-2*border)%2!=0) throw new InvalidDataException("BOX2 requires even height");
        return (width/2,(height-2*border)/2,border);
    }
    static void WriteDisplayBox(RenderTexture source,string path)
    {
        int width=source.width,height=source.height;
        var (w,h,border)=Layout(source);
        long minimumBytes=18L*1024*1024*1024;
        var requested=Environment.GetEnvironmentVariable("GAKUMAS_DISK_FREE_FLOOR_BYTES");
        if (requested!=null && (!long.TryParse(requested,out minimumBytes) || minimumBytes<2L*1024*1024*1024))
            throw new InvalidDataException("Invalid live disk reserve");
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).AvailableFreeSpace < minimumBytes)
            throw new IOException("Insufficient storage for lossless display export");
        if (displayHalf==null)
        {
            var values=new ushort[65536];
            for (int i=0;i<values.Length;i++)
                values[i]=(ushort)(((i&0x7c00)==0x7c00) ? 1024 : EncodeChannel(Mathf.HalfToFloat((ushort)i)));
            displayHalf=values;
        }
        var lut=displayHalf;
        if (!displayInput || !displayOutput || displayInput.width!=width || displayInput.height!=height)
        {
            ReleaseDisplay();
            displayInput=BufferTexture(width,height,TextureFormat.RGBAHalf);
            displayOutput=BufferTexture(w,h,TextureFormat.RGB24);
        }
        var previous=RenderTexture.active;
        try
        {
            RenderTexture.active=source;
            displayInput.ReadPixels(new Rect(0,0,width,height),0,0,false);
            LiveFrameMemory.Mark("half-read");
        }
        finally { RenderTexture.active=previous; }
        var input=displayInput.GetRawTextureData<ushort>();
        LiveFrameMemory.Mark("half-copy");
        // Unity origin is bottom-left in both textures. Equal top/bottom trim preserves that convention.
        var rgb=displayOutput.GetRawTextureData<byte>();
        System.Threading.Tasks.Parallel.For(0,h,new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism=6 }, y=>{
            int a=(2*y+border)*width*4,b=a+4*width,d=y*w*3;
            for (int x=0;x<w;x++,a+=8,b+=8)
                for(int k=0;k<3;k++)
                {
                    int sum=lut[input[a+k]]+lut[input[a+4+k]]+lut[input[b+k]]+lut[input[b+4+k]];
                    if(sum>1020) throw new InvalidDataException("Nonfinite BOX2 input");
                    rgb[d++]=(byte)((sum+2)>>2);
                }
        });
        LiveFrameMemory.Mark("box");
        File.WriteAllBytes(path,DeclareSrgb(displayOutput.EncodeToPNG()));
        pendingSource=source;
        pendingPath=path;
    }

    internal static void WriteReference(RenderTexture target,string path)
    {
        // Only the matching, immediately preceding BOX2 output owns this snapshot.
        // Other diagnostic callers still use the original full-float readback.
        bool current=displayInput && target && pendingSource==target && pendingPath==path
            && displayInput.width==target.width && displayInput.height==target.height;
        pendingSource=null;
        pendingPath=null;
        if (!current)
        {
            File.WriteAllBytes(path+".full.png",Encode(ReadFloat(target),target.width,target.height));
            return;
        }
        int width=target.width,height=target.height;
        if (!referenceOutput) referenceOutput=BufferTexture(width,height,TextureFormat.RGB24);
        var input=displayInput.GetRawTextureData<ushort>();
        var rgb=referenceOutput.GetRawTextureData<byte>();
        var lut=displayHalf;
        // Source is ARGBHalf. Transfer each original channel using EncodeChannel's
        // binary16 LUT, including both guard rows, with no BOX2 average or trim.
        System.Threading.Tasks.Parallel.For(0,height,new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism=6 }, y=>{
            int a=y*width*4,d=y*width*3;
            for (int x=0;x<width;x++,a+=4)
                for (int k=0;k<3;k++)
                {
                    ushort value=lut[input[a+k]];
                    if (value>255) throw new InvalidDataException("PNG 输入含非有限分量");
                    rgb[d++]=(byte)value;
                }
        });
        File.WriteAllBytes(path+".full.png",DeclareSrgb(referenceOutput.EncodeToPNG()));
    }

    internal static Receipt Write(RenderTexture target, string pngPath, Texture2D legacyRgb,
        string rawPngPath = null, Action<byte[],byte[]> saveReadbacks = null)
    {
        pendingSource=null;
        pendingPath=null;
        if (target.sRGB || QualitySettings.activeColorSpace != ColorSpace.Linear)
            throw new InvalidDataException("显示导出要求线性色彩空间与线性相机 RT");
        if(rawPngPath==null && saveReadbacks==null && Box2)
        {
            WriteDisplayBox(target,pngPath);
            if(Environment.GetEnvironmentVariable("GENERIC_DISPLAY_REFERENCE")=="1")
                WriteReference(target,pngPath);
            return null;
        }
        var before = ReadFloat(target);
        var display = Encode(before, target.width, target.height);
        File.WriteAllBytes(pngPath, display);
        if (rawPngPath == null) return null;

        byte[] rawPng = legacyRgb.EncodeToPNG();
        File.WriteAllBytes(rawPngPath, rawPng);
        var after = ReadFloat(target);
        var receipt = new Receipt {
            beforeRtSha256 = Hash(before), afterRtSha256 = Hash(after), displayPngSha256 = Hash(display),
            rawPngSha256 = Hash(rawPng), rawPngFile = Path.GetFileName(rawPngPath)
        };
        saveReadbacks(before, after);
        if (receipt.beforeRtSha256 != receipt.afterRtSha256)
            throw new InvalidDataException("同一相机 RT 在 PNG 导出前后发生变化 "+pngPath);
        return receipt;
    }

    const uint IHDR = 0x49484452, IDAT = 0x49444154, IEND = 0x49454e44, SRGB = 0x73524742;
    static readonly byte[] Signature = {137,80,78,71,13,10,26,10};
    static readonly uint[] CrcTable = MakeCrcTable();
    static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint n = i;
            for (int bit = 0; bit < 8; bit++) n = (n >> 1) ^ ((n & 1) != 0 ? 0xedb88320u : 0u);
            table[i] = n;
        }
        return table;
    }
    static uint Crc(byte[] data, int offset, int count)
    {
        uint crc = 0xffffffffu;
        for (int i = offset; i < offset + count; i++) crc = (crc >> 8) ^ CrcTable[(crc ^ data[i]) & 255u];
        return ~crc;
    }
    static uint ReadU32(byte[] bytes, int offset) =>
        ((uint)bytes[offset] << 24) | ((uint)bytes[offset+1] << 16) | ((uint)bytes[offset+2] << 8) | bytes[offset+3];

    static int Inspect(byte[] png)
    {
        if (png.Length < 33) throw new InvalidDataException("PNG 截断");
        for (int i = 0; i < Signature.Length; i++)
            if (png[i] != Signature[i]) throw new InvalidDataException("PNG 签名无效");
        int srgb = 0;
        bool imageData = false;
        for (int start = 8; start <= png.Length - 12;)
        {
            uint length = ReadU32(png, start), type = ReadU32(png, start+4);
            if (length > (uint)(png.Length-start-12)) throw new InvalidDataException("PNG 块越界");
            int end = start + (int)length + 12;
            if (ReadU32(png,end-4) != Crc(png,start+4,(int)length+4)) throw new InvalidDataException("PNG 块 CRC 错误");
            if ((start == 8) != (type == IHDR)) throw new InvalidDataException("PNG IHDR 次序错误");
            if (type == IHDR && (length != 13 || png[start+16] != 8 || png[start+17] != 2))
                throw new InvalidDataException("显示 PNG 需要 RGB8");
            if (type == SRGB && (++srgb != 1 || imageData || length != 1 || png[start+8] != 0))
                throw new InvalidDataException("PNG sRGB 声明无效");
            if (type == 0x69434350 || type == 0x67414d41 || type == 0x6348524d)
                throw new InvalidDataException("PNG 有未验证的额外色彩描述");
            if (type == IDAT) imageData = true;
            if (type == IEND)
            {
                if (!imageData || length != 0 || end != png.Length) throw new InvalidDataException("PNG 结尾无效");
                return srgb;
            }
            start = end;
        }
        throw new InvalidDataException("PNG 缺少 IEND");
    }
    internal static byte[] DeclareSrgb(byte[] png)
    {
        if (Inspect(png) == 1) return png;
        // 1 字节 rendering intent 0 (perceptual)，标准 PNG 大端 CRC。
        byte[] chunk = {0,0,0,1,115,82,71,66,0,0xae,0xce,0x1c,0xe9};
        const int afterIHDR = 33;
        var output = new byte[checked(png.Length + chunk.Length)];
        Buffer.BlockCopy(png, 0, output, 0, afterIHDR);
        Buffer.BlockCopy(chunk, 0, output, afterIHDR, chunk.Length);
        Buffer.BlockCopy(png, afterIHDR, output, afterIHDR + chunk.Length, png.Length - afterIHDR);
        if (Inspect(output) != 1) throw new InvalidDataException("PNG 缺 sRGB 声明");
        return output;
    }
}
