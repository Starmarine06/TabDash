// Short animations: tabs slide in, changed text fades up, pressed buttons flash and settle.
// Everything is worked out while painting, so a frame only repaints what is moving.
// Kept brief because the tablet link runs at about 10 frames a second.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;

namespace TabDash
{
    // One thing on screen. The key describes it completely, so only changes get repainted.
    class Op
    {
        public string Key, Content, Button; // Content: text without its colour. Button: the key it is part of
        public RectangleF Bounds, Area;     // Area also covers where it moves from
        public Action<Graphics> Paint;
        public long Born;
        public int Span;                    // 0: not entering
        public float Dx, Dy, From;          // starting offset and opacity
        public bool Unsettled;              // needs one more repaint after it stops
    }

    partial class Dash
    {
        const int SwitchTime = 500, TextTime = 300, PressTime = 300, HoldTime = 180;
        static readonly Stopwatch clock = Stopwatch.StartNew();
        readonly System.Windows.Forms.Timer frames = new System.Windows.Forms.Timer { Interval = 33 };

        float alpha = 1, glow;      // for the op being painted
        string lighting;            // the button being drawn
        string pressed;
        long pressedAt;
        string shownTab;
        float barFrom, barTo;
        long barBorn;

        static bool Moving { get { return Settings.Prefs.animate; } }

        // 0 at the start, 1 when done, slowing down towards the end.
        static float Ease(long born, int span)
        {
            float left = 1 - Math.Min(Math.Max((clock.ElapsedMilliseconds - born) / (float)span, 0), 1);
            return 1 - left * left * left;
        }

        float Glow(string button)
        {
            if (button == null || button != pressed) return 0;
            long age = clock.ElapsedMilliseconds - pressedAt;
            if (!Moving) return age < HoldTime ? 1 : 0;
            return 1 - Ease(pressedAt, PressTime);
        }

        static Color Mix(Color from, Color to, float amount)
        {
            if (amount <= 0) return from;
            return Color.FromArgb((int)(from.R + (to.R - from.R) * amount), (int)(from.G + (to.G - from.G) * amount),
                                  (int)(from.B + (to.B - from.B) * amount));
        }

        Color Faded(Color c) { return alpha >= 1 ? c : Color.FromArgb((int)(c.A * Math.Max(alpha, 0)), c); }

        // Decides which of the freshly drawn things should animate in.
        void Animate(List<Op> before, List<Op> after)
        {
            bool first = shownTab == null, switched = !first && shownTab != tab;
            bool newView = switched && View(shownTab) != View(tab);
            int direction = switched && Array.IndexOf(Tabs, tab) < Array.IndexOf(Tabs, shownTab) ? -1 : 1;
            shownTab = tab;

            var old = new Dictionary<string, Op>();
            foreach (var op in before) old[op.Key] = op;
            var texts = new HashSet<string>(before.Where(o => o.Content != null).Select(o => o.Content));
            long now = clock.ElapsedMilliseconds;

            foreach (var op in after)
            {
                op.Area = op.Bounds;
                Op was;
                if (old.TryGetValue(op.Key, out was))
                {
                    op.Born = was.Born; op.Span = was.Span; op.Dx = was.Dx; op.Dy = was.Dy; op.From = was.From;
                    op.Area = was.Area; op.Unsettled = was.Unsettled;
                }
                if (!Moving || first) continue;
                bool deck = op.Bounds.Y >= 615, upper = op.Bounds.Bottom <= 566;
                if (switched && (deck || newView && upper)) SlideIn(op, now, SwitchTime, direction * 48, 0, 0);
                else if (!switched && op.Content != null && !texts.Contains(op.Content)) SlideIn(op, now, TextTime, 0, 8, 0.2f);
            }
        }

        static string View(string name) { return name == "CALENDAR" || name == "ALERTS" ? name : ""; }

        static void SlideIn(Op op, long now, int span, float dx, float dy, float from)
        {
            op.Born = now; op.Span = span; op.Dx = dx; op.Dy = dy; op.From = from;
            var start = op.Bounds;
            start.Offset(dx, dy);
            op.Area = RectangleF.Union(op.Bounds, start);
        }

        // The line under the open tab glides to its new place.
        void Underline(float x, float y, float w)
        {
            if (barTo != x)
            {
                barFrom = barTo == 0 || !Moving ? x : barFrom + (barTo - barFrom) * Ease(barBorn, SwitchTime);
                barTo = x;
                barBorn = clock.ElapsedMilliseconds;
            }
            float from = barFrom, to = barTo;
            long born = barBorn;
            var strip = RectangleF.FromLTRB(Math.Min(from, to) - 2, y - 2, Math.Max(from, to) + w + 2, y + 5);
            Add("underline" + from + "-" + to + Accent.ToArgb(), strip, g =>
            {
                float at = from + (to - from) * (Moving ? Ease(born, SwitchTime) : 1);
                using (var b = new SolidBrush(Accent)) g.FillRectangle(b, at, y, w, 3);
            });
            if (from != to) { var op = next[next.Count - 1]; op.Born = born; op.Span = SwitchTime; op.From = 1; }
        }

        void PaintOp(Graphics g, Op op)
        {
            glow = Glow(op.Button);
            float done = op.Span == 0 ? 1 : Ease(op.Born, op.Span);
            if (done >= 1) { op.Paint(g); return; }
            var state = g.Save();
            g.TranslateTransform(op.Dx * (1 - done), op.Dy * (1 - done));
            alpha = op.From + (1 - op.From) * done;
            op.Paint(g);
            alpha = 1;
            g.Restore(state);
        }

        // Repaints whatever is still moving, and stops the timer once nothing is.
        void Frame()
        {
            bool busy = false;
            long now = clock.ElapsedMilliseconds;
            foreach (var op in ops)
            {
                bool moving = op.Span > 0 && now - op.Born < op.Span
                    || op.Button != null && op.Button == pressed && now - pressedAt < (Moving ? PressTime : HoldTime);
                if (moving || op.Unsettled) Repaint(op.Area);
                op.Unsettled = moving;
                busy |= moving;
            }
            if (!busy) frames.Stop();
        }

        void Repaint(RectangleF area)
        {
            Invalidate(Rectangle.Ceiling(new RectangleF(left + area.X * scale - 1, top + area.Y * scale - 1,
                area.Width * scale + 2, area.Height * scale + 2)));
        }
    }
}
