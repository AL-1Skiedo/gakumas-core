using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_EDITOR
// Passive editor observer. Hooks run only after the corresponding command is recorded.
public abstract class GenericSubmitTrace
{
    public static GenericSubmitTrace Active;
    public abstract void Mask(Camera camera,Light light,bool main,int slot,uint effective);
    public abstract void Lamp(Camera camera,Light light,Material material,MaterialPropertyBlock block,Matrix4x4 model);
    public abstract void Volume(Camera camera,int index,Material material,MaterialPropertyBlock block,bool decal,Matrix4x4 model);
    public abstract void Surface(Camera camera,Renderer renderer,Material material,int slot);
}
#endif

// 资源由 Editor 光学消费者持有。手动提交，不再挂透明 Renderer 或额外的星芒四边形。
public static class GenericBeams
{
    static Mesh mesh;
    static Material material;
    static Matrix4x4[] matrices;
    static MaterialPropertyBlock[] blocks;
    static int count;
    public static void Bind(Mesh geometry, Material shader, int capacity)
    {
        mesh=geometry;
        material=shader;
        count=0;
        matrices=new Matrix4x4[capacity];
        blocks=new MaterialPropertyBlock[capacity];
        for (int i=0;i<capacity;++i)blocks[i]=new MaterialPropertyBlock();
    }
    public static void BeginFrame() => count=0;
    public static MaterialPropertyBlock Add(Matrix4x4 matrix)
    {
        matrices[count]=matrix;
        return blocks[count++];
    }
    public static void Draw(CommandBuffer cmd, Camera camera)
    {
        if(!camera || !mesh || !material)return;
        for(int i=0;i<count;++i)cmd.DrawMesh(mesh,matrices[i],material,0,0,blocks[i]);
#if UNITY_EDITOR
        if(GenericSubmitTrace.Active!=null)for(int i=0;i<count;++i)GenericSubmitTrace.Active.Volume(camera,i,material,blocks[i],false,matrices[i]);
#endif
    }
    public static void Clear()
    {
        mesh=null;
        material=null;
        count=0;
        blocks=null;
        matrices=null;
        GenericPunctual.Clear();
    }
}
