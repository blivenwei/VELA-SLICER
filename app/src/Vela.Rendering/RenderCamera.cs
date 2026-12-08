using System.Numerics;
namespace Vela.Rendering;
public static class RenderCamera
{
    public static Matrix4x4 CreateProjection(float fieldOfView,float aspect,float near,float far) =>
        CreateOpenGlProjection(fieldOfView,aspect,near,far);
    private static Matrix4x4 CreateOpenGlProjection(float fieldOfView,float aspect,float near,float far)
    {
        var result=Matrix4x4.CreatePerspectiveFieldOfView(fieldOfView,aspect,near,far);
        result.M33=(far+near)/(near-far);
        result.M43=2*far*near/(near-far);
        return result;
    }
}
