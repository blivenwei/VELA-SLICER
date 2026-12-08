namespace Vela.Application;

internal sealed record PaintOverlayInputs(PaintMap? Paint, PaintTarget Target, object?[] Meshes)
{
    public bool Same(PaintOverlayInputs? other) => other is not null && ReferenceEquals(Paint, other.Paint) && Target == other.Target
        && Meshes.Length == other.Meshes.Length && Meshes.Zip(other.Meshes).All(x => ReferenceEquals(x.First, x.Second));
}
