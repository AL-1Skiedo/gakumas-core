#if !UNITY_EDITOR
using System;
using UnityEngine;

// Outer tetrahedra use three finite vertices and the three serialized hull rays.
// Intersect the displaced face with the sample point, then interpolate the packed SH.
[Serializable]
public sealed class GenericProbeHull
{
    public int[] faces,cells;
    public double[] matrices;
    public bool HasVolume => cells!=null && cells.Length>0;
    public void Validate()
    {
        if(!HasVolume || cells.Length%4!=0 || matrices?.Length!=cells.Length/4*9 ||
           positions==null || positions.Length%3!=0 || packed?.Length!=positions.Length/3*28 ||
           faces==null || faces.Length%3!=0 || rays?.Length!=positions.Length)
            throw new System.IO.InvalidDataException("Incomplete venue probe volume");
        foreach(int index in cells)CheckIndex(index);
        foreach(int index in faces)CheckIndex(index);
    }
    void CheckIndex(int index)
    {
        if((uint)index>=positions.Length/3)throw new System.IO.InvalidDataException("Invalid venue probe index");
    }
    // Use the serialized inverse cell matrices. Select the largest minimum
    // barycentric coordinate, including at shared boundaries, as in Probes.solve.
    public void SampleVolume(Vector3 at,Vector4[] dest)
    {
        double px=at.x,py=at.y,pz=at.z;
        var origins=positions;
        var matrix=matrices;
        double best=double.NegativeInfinity,x=0,y=0,z=0,w=0;
        int hit=-1;
        for(int j=0,m=0;j<cells.Length;j+=4,m+=9)
        {
            // No remaining coordinate can lift a cell's minimum above an
            // already losing coordinate. Keep the original order on ties.
            int o=3*cells[j+3];
            double dx=px-origins[o],dy=py-origins[o+1],dz=pz-origins[o+2];
            double a=matrix[m]*dx+matrix[m+1]*dy+matrix[m+2]*dz;
            if(a<=best)continue;
            double b=matrix[m+3]*dx+matrix[m+4]*dy+matrix[m+5]*dz;
            if(b<=best)continue;
            double c=matrix[m+6]*dx+matrix[m+7]*dy+matrix[m+8]*dz;
            if(c<=best)continue;
            double last=1-(a+b+c);
            if(last<=best)continue;
            double edge=Math.Min(Math.Min(a,b),Math.Min(c,last));
            if(edge<=best)continue;
            best=edge;hit=j;x=a;y=b;z=c;w=last;
            if(edge>1e-6)break;
        }
        if(hit<0 || double.IsNaN(best))throw new System.IO.InvalidDataException("Nonfinite probe position");
        if(best < -1e-6 && Sample(at,dest))return;
        int i0=cells[hit]*28,i1=cells[hit+1]*28,i2=cells[hit+2]*28,i3=cells[hit+3]*28;
        for(int k=0;k<7;k++)
        {
            Vector4 row=default;
            for(int r=0;r<4;r++)
            {
                int q=4*k+r;
                row[r]=(float)(x*packed[i0+q]+y*packed[i1+q]+z*packed[i2+q]+w*packed[i3+q]);
            }
            dest[k]=row;
        }
    }
    public double[] positions,rays;
    public float[] packed;
    struct D
    {
        public double x,y,z;
        public D(double a,double b,double c){x=a;y=b;z=c;}
        public static D operator +(D a,D b)=>new D(a.x+b.x,a.y+b.y,a.z+b.z);
        public static D operator -(D a,D b)=>new D(a.x-b.x,a.y-b.y,a.z-b.z);
        public static D operator *(D a,double b)=>new D(a.x*b,a.y*b,a.z*b);
        public static double Dot(D a,D b)=>a.x*b.x+a.y*b.y+a.z*b.z;
        public static double Triple(D a,D b,D c)=>a.x*(b.y*c.z-b.z*c.y)+a.y*(b.z*c.x-b.x*c.z)+a.z*(b.x*c.y-b.y*c.x);
    }
    static D Read(double[] a,int i)=>new D(a[3*i],a[3*i+1],a[3*i+2]);
    static double Root(double a,double b,double c,double d,double lo,double hi)
    {
        double F(double t)=>((a*t+b)*t+c)*t+d;
        var l=F(lo);var h=F(hi);
        if(Math.Abs(l)<1e-12)return lo;
        if(Math.Abs(h)<1e-12)return hi;
        if((l>0)==(h>0))return -1;
        for(int n=0;n<64;n++){
            double mid=(lo+hi)*.5;
            if((F(mid)>0)==(l>0))lo=mid;else hi=mid;
        }
        return (lo+hi)*.5;
    }
    public bool Sample(Vector3 at,Vector4[] dest)
    {
        if(faces==null)return false;
        var p=new D(at.x,at.y,at.z);
        for(int i=0;i<faces.Length;i+=3)
        {
            int ia=faces[i],ib=faces[i+1],ic=faces[i+2];
            var x=Read(rays,ia);var y=Read(rays,ib);var z=Read(rays,ic);
            var u=Read(positions,ia)-p;var v=Read(positions,ib)-p;var w=Read(positions,ic)-p;
            double a=D.Triple(x,y,z),b=D.Triple(x,y,w)+D.Triple(x,v,z)+D.Triple(u,y,z);
            double c=D.Triple(x,v,w)+D.Triple(u,y,w)+D.Triple(u,v,z),d=D.Triple(u,v,w);
            if(a>=0&&b>=0&&c>=0&&d>0 || a<=0&&b<=0&&c<=0&&d<0)continue;
            double r1=0,r2=0,bound;
            if(a!=0){
                bound=1+Math.Max(Math.Abs(b),Math.Max(Math.Abs(c),Math.Abs(d)))/Math.Abs(a);
                double disc=b*b-3*a*c;
                if(disc>0){double h=Math.Sqrt(disc)/Math.Abs(3*a),m=-b/(3*a);r1=Math.Max(0,m-h);r2=Math.Max(0,m+h);}
            }else if(b!=0){bound=1+Math.Max(Math.Abs(c),Math.Abs(d))/Math.Abs(b);r2=Math.Max(0,-c/(2*b));}
            else if(c!=0)bound=1+Math.Abs(d/c);
            else continue;
            for(int j=0;j<3;j++){
                double lo=j==0?0:j==1?r1:r2,hi=j==0?r1:j==1?r2:bound;
                if(hi<=lo)continue;
                double t=Root(a,b,c,d,lo,hi);if(t<0)continue;
                var left=u+x*t;var first=v+y*t-left;var second=w+z*t-left;
                double m=D.Dot(first,first),n=D.Dot(second,second),k=D.Dot(first,second),den=m*n-k*k;
                if(den<=0)continue;
                double s=-D.Dot(left,first),h=-D.Dot(left,second);
                double wb=(s*n-h*k)/den,wc=(h*m-s*k)/den,wa=1-wb-wc;
                if(Math.Min(wa,Math.Min(wb,wc)) < -1e-6)continue;
                var residual=left+first*wb+second*wc;
                if(D.Dot(residual,residual)>1e-10)continue;
                for(int q=0;q<28;q++){
                    int axis=q/4;
                    var row=dest[axis];
                    row[q%4]=(float)(wa*packed[ia*28+q]+wb*packed[ib*28+q]+wc*packed[ic*28+q]);
                    dest[axis]=row;
                }
                return true;
            }
        }
        return false;
    }
}
#endif
