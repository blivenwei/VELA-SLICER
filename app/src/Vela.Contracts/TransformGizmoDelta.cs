namespace Vela.Contracts;

/// <summary>SurfaceText: the text tool's handle, one ring about the basis Z with an arrow grabber and a move cube at the pivot; a
/// ring release reports Mode = Rotate.</summary>
public enum TransformGizmoMode { None, Move, Rotate, Scale, SurfaceText }
/// <summary>Editing axes: bed/world, selected instance/object, or selected part/local.</summary>
public enum TransformCoordinateSystem { World, Object, Local }
/// <summary>One instance's own world delta (object coordinates of several instances, the move's bed rule), native row-major,
/// column-vector convention.</summary>
/// <remarks><c>VolumeIndex</c> >= 0: the delta of that part of the instance only (Alt with parts).</remarks>
public sealed record TransformInstanceDelta(int ObjectIndex, int InstanceIndex, double[] WorldMatrix, int VolumeIndex = -1);
/// <summary>World-space delta frozen at release; matrix uses native row-major, column-vector convention. <c>Instances</c>, when
/// present, is the delta of each instance as the preview drew it (it replaces <c>WorldMatrix</c> for those instances).</summary>
public sealed record TransformGizmoDelta(TransformGizmoMode Mode, double[] WorldMatrix, long Revision, IReadOnlyList<TransformInstanceDelta>? Instances = null);
/// <summary>Candidate values while dragging: millimetres, degrees or percentages by mode; never a document edit.</summary>
public readonly record struct TransformGizmoFeedback(TransformGizmoMode Mode, int Handle, float X, float Y, float Z);
