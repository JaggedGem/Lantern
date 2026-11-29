using Lantern.Configuration;

namespace Lantern.UI;

/// <summary>
/// Small, purposeful list-row feedback animations tied to real state changes.
/// One shared Windows Forms timer drives every active row animation; all work
/// happens on the UI thread with no allocation per tick. Rows end with their
/// default appearance, so disabling animations loses nothing but the flash.
/// </summary>
internal static class Animations
{
    private sealed class RowAnimation(ListViewItem item, Color startColor, int durationMs, bool removal = false)
    {
        public readonly ListViewItem Item = item;
        public readonly Color Start = startColor;
        public readonly Color Origin = item.BackColor;
        public int Elapsed;
        public readonly int Duration = Math.Max(1, durationMs);
        public readonly bool Removal = removal;
    }

    private static readonly object Sync = new();
    private static readonly List<RowAnimation> Active = [];
    private static System.Windows.Forms.Timer? _timer;
    private static bool _enabled = true;

    public static bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) StopTimer(clearAnimations: true);
        }
    }

    public static void ApplyPreference(LanternSettings settings) => Enabled = settings.ShowAnimations;

    /// <summary>Flashes a row to communicate that it appeared, changed or finished,
    /// then eases the highlight back to the row's resting color.</summary>
    public static void Flash(ListViewItem? item, Color highlight, int durationMs = 700)
    {
        if (!_enabled || item is null || item.ListView is not { IsHandleCreated: true }) return;
        lock (Sync)
        {
            Active.RemoveAll(animation => animation.Item == item || !IsAlive(animation.Item));
            Active.Add(new RowAnimation(item, highlight, durationMs));
            StartTimer();
        }
    }

    /// <summary>Fades a row out before removal so deletion does not feel abrupt.</summary>
    public static void FadeOutAndRemove(ListView list, string itemKey)
    {
        if (!_enabled)
        {
            list.Items.RemoveByKey(itemKey);
            return;
        }
        var item = list.Items[itemKey];
        if (item is null) return;
        lock (Sync)
        {
            var animation = new RowAnimation(item, Blend(item.BackColor, Color.Gray, 0.45), 320, removal: true);
            Active.RemoveAll(candidate => candidate.Item == item);
            Active.Add(animation);
            StartTimer();
        }
    }

    private static bool IsAlive(ListViewItem item) => item.ListView is { IsDisposed: false };

    /// <summary>Stops every animation; called when the main window closes.</summary>
    public static void Shutdown() => StopTimer(clearAnimations: true);

    private static void StartTimer()
    {
        if (_timer is { }) return;
        var timer = new System.Windows.Forms.Timer { Interval = 33 };
        timer.Tick += (_, _) => Tick();
        _timer = timer;
        timer.Start();
    }

    private static void StopTimer(bool clearAnimations)
    {
        lock (Sync)
        {
            if (clearAnimations)
            {
                foreach (var animation in Active)
                    if (IsAlive(animation.Item) && !animation.Removal)
                        animation.Item.BackColor = animation.Origin;
                Active.Clear();
            }
        }
        _timer?.Stop();
        _timer?.Dispose();
        _timer = null;
    }

    private static void Tick()
    {
        List<ListViewItem>? removals = null;
        lock (Sync)
        {
            for (var index = Active.Count - 1; index >= 0; index--)
            {
                var animation = Active[index];
                if (!IsAlive(animation.Item))
                {
                    Active.RemoveAt(index);
                    continue;
                }
                animation.Elapsed += 33;
                var progress = Math.Min(1.0, (double)animation.Elapsed / animation.Duration);
                // Ease-out so the flash starts strong and settles quickly.
                var eased = 1 - Math.Pow(1 - progress, 2);
                var color = Blend(animation.Start, animation.Origin, eased);
                animation.Item.BackColor = color;
                if (animation.Removal && progress >= 1.0)
                {
                    (removals ??= []).Add(animation.Item);
                    Active.RemoveAt(index);
                }
                else if (progress >= 1.0)
                {
                    animation.Item.BackColor = animation.Origin;
                    Active.RemoveAt(index);
                }
            }
            if (Active.Count == 0)
            {
                _timer?.Stop();
                _timer?.Dispose();
                _timer = null;
            }
        }
        if (removals is { })
            foreach (var item in removals)
                item.ListView?.Items.Remove(item);
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount)
        );
    }

    internal static Color WithAlpha(Color color, int alpha) => Color.FromArgb(alpha, color);
}
