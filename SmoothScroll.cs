using System;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GameDeck
{
    // Browser-like smooth wheel scrolling for a ScrollViewer: each notch moves the target,
    // the offset glides toward it every frame (time-based easing, so it is the same at 60 or 144 Hz).
    public sealed class SmoothScroll
    {
        readonly ScrollViewer _sv;
        readonly double _step;
        double _target;
        bool _running;
        TimeSpan _last;

        SmoothScroll(ScrollViewer sv, double step)
        {
            _sv = sv;
            _step = step;
            sv.PreviewMouseWheel += OnWheel;
            sv.ScrollChanged += (s, e) => { if (!_running) _target = sv.VerticalOffset; };
        }

        public static void Attach(ScrollViewer sv, double pixelsPerNotch = 96) => new SmoothScroll(sv, pixelsPerNotch);

        void OnWheel(object sender, MouseWheelEventArgs e)
        {
            e.Handled = true;
            if (!_running) _target = _sv.VerticalOffset;
            _target = Math.Clamp(_target - e.Delta / 120.0 * _step, 0, _sv.ScrollableHeight);
            if (_running) return;
            _running = true;
            _last = TimeSpan.Zero;
            CompositionTarget.Rendering += OnFrame;
        }

        void OnFrame(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            double dt = _last == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _last).TotalSeconds, 0, 0.05);
            if (now == _last) return;              // same frame reported twice
            _last = now;

            // the page can get shorter while it glides (a group closes, the list is emptied) or be hidden: the target
            // follows, otherwise it would never be reached and this would go on at every frame, even with the panel closed
            _target = Math.Min(_target, _sv.ScrollableHeight);
            double cur = _sv.VerticalOffset;
            double diff = _target - cur;
            if (Math.Abs(diff) < 0.5 || !_sv.IsVisible)
            {
                _sv.ScrollToVerticalOffset(_target);
                CompositionTarget.Rendering -= OnFrame;
                _running = false;
                return;
            }
            double k = 1 - Math.Exp(-dt * 14);     // ~ 250 ms to settle
            _sv.ScrollToVerticalOffset(cur + diff * k);
        }
    }
}
