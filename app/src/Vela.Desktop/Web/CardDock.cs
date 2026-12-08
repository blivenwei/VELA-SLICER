using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;

namespace Vela.Desktop.Web;

/// <summary>
/// Loupe over the online model cards: the grid stays where it is; cards near the pointer grow in place, the nearer the bigger,
/// and overlap their neighbours (bigger above smaller).
/// <list type="bullet">
/// <item>Size follows the pointer's distance from a card's <em>centre</em> continuously (<see cref="Pull"/>): pointed card
/// 1 + <see cref="Peak"/>, side neighbours a quarter of that, corners nothing.</item>
/// <item>Each card scales about a point <see cref="Lean"/> of the way from its centre toward the pointer, so a growing neighbour
/// is nudged away a little while the pointed card stays put; cards that do not grow do not move.</item>
/// <item>Performance: the UI thread only computes targets on pointer moves; the compositor eases each card from wherever it is
/// (render thread). The shadow is drawn once per card and only fades.</item>
/// <item>Scrolling under the pointer relaxes everything until the pointer moves again. Reduced motion: only the card under the
/// pointer lifts, at once.</item>
/// </list>
/// </summary>
internal sealed class CardDock
{
    /// <summary>Extra scale of a large card with the pointer on its centre (1.20×).</summary>
    internal const double Peak = 0.20;
    /// <summary>Extra scale of a small card (half size): 2.4× brings it to the large card's lifted size (0.5 × 2.4 = 1.2).</summary>
    internal const double SmallPeak = 1.4;
    /// <summary>Reach of the lift, in cells (card plus gap) from a card's centre: 1.5 keeps the pointed card clearly the one lifted
    /// (a side neighbour a quarter, corners nothing).</summary>
    internal const double Reach = 1.5;
    /// <summary>Ease time, matching a spring (stiffness 170, damping 22: no visible overshoot, settled in ≈ 0.35 s), the same up and
    /// down. A spring keeps its speed when the target moves; the compositor has none, so a curve that starts at full speed
    /// (<see cref="Follow"/>) stands in for it.</summary>
    internal static readonly TimeSpan EaseTime = TimeSpan.FromMilliseconds(350);
    /// <summary>
    /// Decelerate curve that starts at full speed: every pointer move restarts the ease from the current value, so a curve
    /// starting from rest stalls at each move and reads as stutter.
    /// </summary>
    private static readonly Easing Follow = new SplineEasing(0, 0, 0.2, 1);
    /// <summary>Lift changes smaller than this are not sent (the compositor eases the rest).</summary>
    private const double Retarget = 0.01;
    /// <summary>Shadow opacity steps: the shadow is a property transition on the UI thread, so it is updated more coarsely.</summary>
    private const double ShadowStep = 0.08;
    /// <summary>Share of the way from a card's centre toward the pointer that the card scales about: a neighbour grown to 1.33× moves
    /// ≈ 13 DIPs away, one at 1.15× ≈ 8, the pointed card hardly at all.</summary>
    internal const double Lean = 0.3;

    private readonly Panel cards;
    private Point? pointer;

    public CardDock(Panel cards)
    {
        this.cards = cards;
        cards.Background ??= Brushes.Transparent; // the gaps hit-test too: crossing them is one continuous track
        cards.PointerMoved += (_, e) => { pointer = e.GetPosition(cards); Update(); };
        // Any exit relaxes. The cards have no tooltip, whose own window under the pointer used to raise false exits.
        cards.PointerExited += (_, _) => Relax();
    }

    public void Relax()
    {
        pointer = null;
        Update();
    }

    private void Update()
    {
        var motion = UiMotionSettings.Enabled;
        foreach (var child in cards.Children)
            if (child is Card { IsVisible: true } card) // recycled spare cards are hidden
            {
                var cell = new Size(card.Bounds.Width + card.Margin.Right, card.Bounds.Height + card.Margin.Bottom);
                if (pointer is { } p) card.Lift(Target(card.Bounds, cell, p, motion), motion ? Origin(card.Bounds, p) : null, motion);
                else card.Lift(0, null, motion);
            }
    }

    /// <summary>Lift at <paramref name="r"/> cells from a card's centre: cosine, 1 at 0, 0 from <see cref="Reach"/>.</summary>
    internal static double PullAt(double r) => r >= Reach ? 0 : (Math.Cos(Math.PI * r / Reach) + 1) / 2;

    /// <summary>Lift (share of <see cref="Peak"/>) of a card: <see cref="PullAt"/> of the pointer's distance from the card's centre,
    /// in cells. 1 at the centre, ≈ 0.78 midway between two cards, ≈ 0.55 at a four-card crossing, 0.25 for a side neighbour,
    /// ≈ 0 for a corner one.</summary>
    internal static double Pull(Rect card, Size cell, Point pointer)
    {
        if (cell.Width <= 0 || cell.Height <= 0) return 0;
        var dx = (pointer.X - card.Center.X) / cell.Width;
        var dy = (pointer.Y - card.Center.Y) / cell.Height;
        return PullAt(Math.Sqrt((dx * dx) + (dy * dy)));
    }

    internal static double Target(Rect card, Size cell, Point pointer, bool motion = true) =>
        motion ? Pull(card, cell, pointer) : card.Contains(pointer) ? 1 : 0;

    internal static Point Origin(Rect card, Point pointer) =>
        card.Center + ((pointer - card.Center) * Lean) - card.TopLeft;

    internal static Rect Drawn(Rect card, double scale, Point origin)
    {
        var o = card.TopLeft + new Vector(origin.X, origin.Y);
        return new Rect(o.X + ((card.Left - o.X) * scale), o.Y + ((card.Top - o.Y) * scale), card.Width * scale, card.Height * scale);
    }

    /// <summary>Stacking of a card by its lift, in 20 bands: a bigger card is always above a smaller one (with fewer bands two lifted
    /// cards shared the top one and the later one covered the pointed card).</summary>
    internal static int Layer(double lift) => lift <= 0.02 ? 0 : 1 + (int)Math.Round(lift * 20);

    internal static bool Worth(double sent, double target) =>
        Math.Abs(target - sent) >= Retarget || (target != sent && (target == 0 || target == 1));

    internal sealed class Card : Border
    {
        protected override Type StyleKeyOverride => typeof(Border);

        // Drawn once (fixed blur, cached); only its opacity changes, with a property transition: a cheap compositor value,
        // nothing re-rendered. Only the few cards around the pointer are ever transitioning.
        private readonly Border shadow = new()
        {
            CornerRadius = new CornerRadius(8), Background = ShellStyles.Surface, Opacity = 0,
            BoxShadow = BoxShadows.Parse("0 16 34 0 #5A000000"),
        };
        private double sent;
        private long restSince; // Environment.TickCount64 when the lift went to 0; 0 = at rest long since

        internal double Scale => 1 + (Peak * sent);

        internal Point Origin { get; private set; }

        internal double Peak { get; set; } = CardDock.Peak;

        internal event Action<bool>? Expanded;
        private bool expanded;

        public Card(Control content)
        {
            Child = new Panel { Children = { shadow, content } };
        }

        /// <param name="target">Lift (share of <see cref="Peak"/>).</param>
        /// <param name="origin">Point to scale about (card space); null keeps the last one, so a shrinking card does not slide.</param>
        internal void Lift(double target, Point? origin, bool motion)
        {
            var to = origin ?? (sent > 0 ? Origin : new Point(Bounds.Width / 2, Bounds.Height / 2));
            // Moving the origin moves a lifted card by (move × extra scale): resent once that reaches about half a DIP.
            var moves = sent > 0 && (Math.Abs(to.X - Origin.X) + Math.Abs(to.Y - Origin.Y)) * Peak * Math.Max(sent, target) >= 0.5;
            if (!Worth(sent, target) && !moves) return;
            // At rest the origin is invisible: place it at once, else it would glide in from where it was while the card grows.
            var still = sent == 0 && Environment.TickCount64 - restSince >= EaseTime.TotalMilliseconds;
            if (target == 0 && sent > 0) restSince = Environment.TickCount64;
            sent = target;
            Origin = to;
            ZIndex = Layer(target); // a set to the same value is free: changes only between bands
            if (target >= 0.5 != expanded) { expanded = target >= 0.5; Expanded?.Invoke(expanded); }
            var depth = target * target;
            if (Math.Abs(depth - shadow.Opacity) >= ShadowStep || depth is 0 or 1)
            {
                shadow.Transitions = motion ? ShadowEase : null;
                shadow.Opacity = depth;
            }
            if (ElementComposition.GetElementVisual(this) is not { } card) return;
            if (still) { card.ImplicitAnimations = null; card.CenterPoint = new Vector3D(to.X, to.Y, 0); }
            card.ImplicitAnimations = motion ? Animations.For(card.Compositor) : null;
            var scale = 1 + (Peak * target);
            card.CenterPoint = new Vector3D(to.X, to.Y, 0);
            card.Scale = new Vector3D(scale, scale, 1);
        }

        internal void Reset()
        {
            sent = 0;
            restSince = 0;
            ZIndex = 0;
            shadow.Transitions = null;
            shadow.Opacity = 0;
            if (expanded) { expanded = false; Expanded?.Invoke(false); }
            if (ElementComposition.GetElementVisual(this) is { } card) { card.ImplicitAnimations = null; card.Scale = new Vector3D(1, 1, 1); }
        }

        private static readonly Avalonia.Animation.Transitions ShadowEase = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = EaseTime, Easing = Follow }];
    }

    private static class Animations
    {
        private static Compositor? owner;
        private static ImplicitAnimationCollection? set;

        internal static ImplicitAnimationCollection For(Compositor compositor)
        {
            if (owner != compositor) { owner = compositor; set = Build(compositor); }
            return set!;
        }

        private static ImplicitAnimationCollection Build(Compositor compositor)
        {
            var scale = compositor.CreateVector3DKeyFrameAnimation();
            scale.Target = "Scale";
            scale.Duration = EaseTime;
            scale.InsertExpressionKeyFrame(1f, "this.FinalValue", Follow);
            var origin = compositor.CreateVector3DKeyFrameAnimation();
            origin.Target = "CenterPoint";
            origin.Duration = EaseTime;
            origin.InsertExpressionKeyFrame(1f, "this.FinalValue", Follow);
            var collection = compositor.CreateImplicitAnimationCollection();
            collection["Scale"] = scale;
            collection["CenterPoint"] = origin;
            return collection;
        }
    }
}
