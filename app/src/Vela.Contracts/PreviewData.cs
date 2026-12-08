using System.Runtime.InteropServices;
namespace Vela.Contracts;

[Flags]
public enum PreviewFlags : byte { None = 0, InternalOnly = 1, HasSegment = 2, PhysicalToolUnknown = 4 }
public enum PreviewMoveType : byte
{ Noop, Retract, Unretract, Seam, ToolChange, ColorChange, PausePrint, CustomGcode, Travel, Wipe, Extrude }
public enum PreviewRole : ushort
{
    None, Perimeter, ExternalPerimeter, OverhangPerimeter, InternalInfill, SolidInfill, TopSolidInfill,
    BottomSurface, Ironing, BridgeInfill, InternalBridgeInfill, GapFill, Skirt, Brim, SupportMaterial,
    SupportMaterialInterface, SupportTransition, WipeTower, Custom, Mixed
}
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct PreviewInfo
{
    public uint SchemaVersion, RecordStride;
    public ulong Generation, MoveCount;
    public uint LayerCount, FilamentCount;
    public float NormalTimeSeconds, StealthTimeSeconds;
    public float MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
}
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct PreviewMove
{
    public float StartX, StartY, StartZ, EndX, EndY, EndZ;
    public float DeltaExtruder, Feedrate, ActualFeedrate, Width, Height, Mm3PerMm;
    public float TravelDistance, FanSpeed, Temperature, PressureAdvance, Acceleration, Jerk;
    public float TimeNormal, TimeStealth, LayerDuration, PrintZ;
    public uint GcodeId, LayerId;
    public int ObjectLabelId;
    public PreviewRole ExtrusionRole;
    public PreviewMoveType MoveType;
    public byte LogicalExtruderId, ColorId;
    public PreviewFlags Flags;
    public byte PhysicalToolId, ReservedByte;
    public uint Reserved;
}
