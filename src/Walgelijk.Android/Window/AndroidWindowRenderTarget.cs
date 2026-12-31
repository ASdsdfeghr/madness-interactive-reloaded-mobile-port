using System.Numerics;

namespace Walgelijk.Android;

internal sealed class AndroidWindowRenderTarget : RenderTarget
{
    private Vector2 size;

    public AndroidWindowRenderTarget()
    {
        Flags = RenderTargetFlags.DepthStencil;
    }

    public override Vector2 Size
    {
        get => size;
        set
        {
            size = value;
            ProjectionMatrix = OrthographicMatrix;
        }
    }
}
